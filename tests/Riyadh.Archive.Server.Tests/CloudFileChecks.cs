using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

internal static class CloudFileChecks
{
    sealed record Started(Guid UploadId);
    internal static async Task Run(ProcessStartInfo original, Database database, ServerCrypto crypto, AuthResponse employee, AuthResponse other, string root, Action<bool,string> check)
    {
        var settings = new ProcessStartInfo(original.FileName) { WorkingDirectory=original.WorkingDirectory, UseShellExecute=false, CreateNoWindow=true, RedirectStandardOutput=true, RedirectStandardError=true };
        foreach(var argument in original.ArgumentList) settings.ArgumentList.Add(argument);
        foreach(var pair in original.Environment) settings.Environment[pair.Key]=pair.Value;
        var disk = Path.Combine(root,".artifacts","unused-cloud-root-"+Guid.NewGuid().ToString("N"));
        settings.Environment["RR_HOSTING"]="vercel";
        settings.Environment["RR_FILE_STORAGE"]="postgres";
        settings.Environment["RR_FILE_ROOT"]=disk;
        settings.Environment["PORT"]="5191";
        settings.Environment["ASPNETCORE_ENVIRONMENT"]="Production";
        settings.Environment["CRON_SECRET"]=Secrets.Token();
        using var http = new HttpClient { BaseAddress=new Uri("http://127.0.0.1:5191/"), Timeout=TimeSpan.FromSeconds(30) };
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto","https");
        http.DefaultRequestHeaders.Add("X-Forwarded-For","203.0.113.18");
        Process? process=null; Task<string>? output=null, errors=null;
        async Task Start()
        {
            process=Process.Start(settings)!; output=process.StandardOutput.ReadToEndAsync(); errors=process.StandardError.ReadToEndAsync();
            for(int i=0;i<80;i++)
            {
                try { using var ready=await http.GetAsync("health/ready"); if(ready.IsSuccessStatusCode)return; } catch(HttpRequestException) { }
                if(process.HasExited)throw new Exception("Cloud server exited: "+await errors);
                await Task.Delay(100);
            }
            throw new Exception("Cloud server readiness timeout.");
        }
        async Task Stop()
        {
            if(process is null)return;
            if(!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
            await output!; await errors!; process.Dispose(); process=null;
        }
        async Task<HttpResponseMessage> Send(HttpMethod method,string path,string token,object? body=null,byte[]? bytes=null)
        {
            using var request=new HttpRequestMessage(method,path);
            request.Headers.Authorization=new("Bearer",token);
            if(body is not null)request.Content=JsonContent.Create(body);
            if(bytes is not null)request.Content=new ByteArrayContent(bytes);
            return await http.SendAsync(request);
        }
        try
        {
            await Start();
            using(var transport=await Send(HttpMethod.Get,"api/files/transport",employee.Token))
                check(transport.IsSuccessStatusCode&&(await transport.Content.ReadAsStringAsync()).Contains("\"chunked\":true"),"Vercel advertises chunked transport");
            var file=Guid.NewGuid();var data=RandomNumberGenerator.GetBytes(5*CloudFiles.ChunkSize+57);
            using var begin=await Send(HttpMethod.Post,$"api/files/{file}/uploads",employee.Token,new{length=data.Length,sha256=Convert.ToHexString(SHA256.HashData(data))});
            begin.EnsureSuccessStatusCode();var upload=(await begin.Content.ReadFromJsonAsync<Started>())!.UploadId;
            using(var blocked=await Send(HttpMethod.Put,$"api/files/uploads/{upload}/0",other.Token,bytes:data[..CloudFiles.ChunkSize]))
                check(blocked.StatusCode==HttpStatusCode.NotFound,"other account cannot write upload chunks");
            using(var large=await Send(HttpMethod.Put,$"api/files/uploads/{upload}/0",employee.Token,bytes:new byte[CloudFiles.ChunkSize+1]))
                check(large.StatusCode==HttpStatusCode.RequestEntityTooLarge,"oversized upload chunk rejected");
            using(var missing=await Send(HttpMethod.Post,$"api/files/uploads/{upload}/complete",employee.Token,new{}))
                check(missing.StatusCode==HttpStatusCode.BadRequest,"incomplete upload cannot become readable");
            for(int offset=0,part=0;offset<data.Length;offset+=CloudFiles.ChunkSize,part++)
            {
                var body=data.AsSpan(offset,Math.Min(CloudFiles.ChunkSize,data.Length-offset)).ToArray();
                using var response=await Send(HttpMethod.Put,$"api/files/uploads/{upload}/{part}",employee.Token,bytes:body);response.EnsureSuccessStatusCode();
                if(part==1) { await Stop(); await Start(); }
            }
            using(var complete=await Send(HttpMethod.Post,$"api/files/uploads/{upload}/complete",employee.Token,new{})) complete.EnsureSuccessStatusCode();
            using(var repeat=await Send(HttpMethod.Post,$"api/files/uploads/{upload}/complete",employee.Token,new{}))
                check(repeat.IsSuccessStatusCode,"completion is idempotent");
            await Stop(); await Start();
            using(var download=await Send(HttpMethod.Get,$"api/files/{file}",employee.Token))
                check(download.IsSuccessStatusCode&&download.Headers.TransferEncodingChunked==true&&(await download.Content.ReadAsByteArrayAsync()).SequenceEqual(data),"5 MiB file streams and survives instance changes during and after upload");
            check(await CloudFiles.Verify(database,crypto,file,employee.User.Id,data.LongLength,Convert.ToHexString(SHA256.HashData(data)),CancellationToken.None),"recovery verifier reads durable encrypted chunks");
            using(var denied=await Send(HttpMethod.Get,$"api/files/{file}",other.Token)) check(denied.StatusCode==HttpStatusCode.NotFound,"durable download keeps account isolation");
            using(var immutable=await Send(HttpMethod.Put,$"api/files/uploads/{upload}/0",employee.Token,bytes:data[..CloudFiles.ChunkSize]))
                check(immutable.StatusCode==HttpStatusCode.NotFound,"published chunks cannot be changed");
            check(!Directory.Exists(disk),"cloud storage does not create a local file root");
            using(var db=database.Connect())using(var query=Database.Cmd(db,"SELECT payload FROM rr.file_upload_chunks WHERE upload_id=@id AND part=0",("id",upload)))
                check(!((byte[])query.ExecuteScalar()!).AsSpan().SequenceEqual(data.AsSpan(0,CloudFiles.ChunkSize)),"persistent chunks are encrypted at rest");
            using(var legacy=await Send(HttpMethod.Put,$"api/files/{Guid.NewGuid()}",employee.Token,bytes:new byte[1]))check(legacy.StatusCode==HttpStatusCode.UpgradeRequired,"cloud rejects legacy upload with a client upgrade message");
            using(var deniedCron=await http.GetAsync("api/internal/cleanup"))check(deniedCron.StatusCode==HttpStatusCode.Unauthorized,"cleanup rejects missing cron credential");
            using(var cron=await Send(HttpMethod.Get,"api/internal/cleanup",settings.Environment["CRON_SECRET"]!))check(cron.IsSuccessStatusCode,"authenticated Vercel cleanup runs");
            var personal=new PersonalPut(Guid.NewGuid(),"avatar",0,1,new string('A',5*CloudFiles.ChunkSize));
            var json=JsonSerializer.SerializeToUtf8Bytes(personal,new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using var beginJson=await Send(HttpMethod.Post,$"api/files/{Guid.NewGuid()}/uploads",employee.Token,new{length=json.Length,sha256=Convert.ToHexString(SHA256.HashData(json))});
            beginJson.EnsureSuccessStatusCode();var staged=(await beginJson.Content.ReadFromJsonAsync<Started>())!.UploadId;
            for(int offset=0,part=0;offset<json.Length;offset+=CloudFiles.ChunkSize,part++)
            {
                using var response=await Send(HttpMethod.Put,$"api/files/uploads/{staged}/{part}",employee.Token,bytes:json.AsSpan(offset,Math.Min(CloudFiles.ChunkSize,json.Length-offset)).ToArray());response.EnsureSuccessStatusCode();
            }
            using(var arbitrary=await Send(HttpMethod.Post,$"api/files/uploads/{staged}/dispatch/admin",employee.Token,new{}))check(arbitrary.StatusCode==HttpStatusCode.BadRequest,"large JSON cannot dispatch arbitrary routes");
            using(var forbidden=await Send(HttpMethod.Post,$"api/files/uploads/{staged}/dispatch/personal",other.Token,new{}))check(forbidden.StatusCode==HttpStatusCode.NotFound,"large JSON staging remains owner scoped");
            using(var dispatched=await Send(HttpMethod.Post,$"api/files/uploads/{staged}/dispatch/personal",employee.Token,new{}))
                check(dispatched.IsSuccessStatusCode&&(await dispatched.Content.ReadFromJsonAsync<PersonalResult>())!.ServerRevision==1,"large JSON uses original authenticated personal handler");
            using(var db=database.Connect())using(var query=Database.Cmd(db,"SELECT payload FROM rr.personal WHERE user_id=@u AND name='avatar'",("u",employee.User.Id)))
                check((string)query.ExecuteScalar()! == personal.EncryptedPayload,"5 MiB personal JSON survives chunked dispatch intact");
        }
        finally { await Stop(); }
    }
}
