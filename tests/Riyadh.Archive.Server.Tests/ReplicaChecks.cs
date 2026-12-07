using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

internal static class ReplicaChecks
{
    internal static async Task Run(ProcessStartInfo original,Database database,ServerCrypto crypto,HttpClient firstApi,
        AuthResponse employee,AuthResponse manager,SyncPut originalUpload,Guid document,Guid device,
        Guid file,byte[] contents,string password,string root,Action<bool,string> check)
    {
        var settings=new ProcessStartInfo(original.FileName)
        {
            WorkingDirectory=original.WorkingDirectory, UseShellExecute=false, CreateNoWindow=true,
            RedirectStandardOutput=true, RedirectStandardError=true
        };
        foreach(var argument in original.ArgumentList)settings.ArgumentList.Add(argument);
        foreach(var entry in original.Environment)settings.Environment[entry.Key]=entry.Value;
        settings.Environment["ASPNETCORE_URLS"]="http://127.0.0.1:5190";

        using var migrationGuard=database.Connect();
        using var guardTransaction=migrationGuard.BeginTransaction();
        using (var gate=Database.Cmd(migrationGuard,"SELECT pg_advisory_xact_lock(78235521)"))gate.ExecuteNonQuery();

        using var replica=Process.Start(settings)??throw new InvalidOperationException("Could not start the second API process.");
        var stdout=replica.StandardOutput.ReadToEndAsync();
        var stderr=replica.StandardError.ReadToEndAsync();
        using var http=new HttpClient{BaseAddress=new Uri("http://127.0.0.1:5190"),Timeout=TimeSpan.FromSeconds(8)};
        async Task<HttpResponseMessage> Send(HttpMethod method,string path,string? token=null,object? body=null)
        {
            using var request=new HttpRequestMessage(method,path);
            if(token is not null)request.Headers.Authorization=new("Bearer",token);
            if(body is not null)request.Content=JsonContent.Create(body);
            request.Headers.Add("X-Archive-Schema","3");
            return await http.SendAsync(request);
        }

        try
        {
            var ready=false;
            for(var attempt=0;attempt<40&&!replica.HasExited;attempt++)
            {
                try{using var response=await Send(HttpMethod.Get,"health/ready");ready=response.IsSuccessStatusCode;}
                catch(HttpRequestException){}
                if(ready)break;
                await Task.Delay(250);
            }
            check(ready&&!replica.HasExited,"second API starts on the installed schema even while the migration gate is held");
            guardTransaction.Rollback();
            using(var response=await Send(HttpMethod.Get,"api/sync/documents/"+document,employee.Token))
                check(response.IsSuccessStatusCode&&(await response.Content.ReadFromJsonAsync<RemoteDocument>())?.ServerRevision==5,
                    "employee session and latest document revision are available across API instances");
            using(var response=await Send(HttpMethod.Put,"api/sync/document",employee.Token,originalUpload))
                check(response.IsSuccessStatusCode&&(await response.Content.ReadFromJsonAsync<SyncResult>())?.ServerRevision==1,
                    "replayed operation returns the original receipt across API instances");
            using(var response=await Send(HttpMethod.Get,"api/files/"+file,employee.Token))
                check(response.IsSuccessStatusCode&&(await response.Content.ReadAsByteArrayAsync()).SequenceEqual(contents),
                    "a file uploaded on one instance decrypts on the second using shared storage");
            using(var response=await Send(HttpMethod.Get,"api/files/"+file,manager.Token))
                check(response.StatusCode==HttpStatusCode.NotFound,"archive file isolation survives an API instance switch");
            using(var response=await Send(HttpMethod.Post,"api/auth/login",body:new LoginRequest(employee.User.Phone,password,Guid.NewGuid())))
                check(response.StatusCode==HttpStatusCode.Conflict,"a second device is refused by the other API while the first lease remains active");
            using(var response=await Send(HttpMethod.Post,"api/session/renew",employee.Token,new{}))
            {
                response.EnsureSuccessStatusCode();
                using var json=JsonDocument.Parse(await response.Content.ReadAsStringAsync());
                var signed=json.RootElement.GetProperty("signedLease").GetString()!;
                var payload=Convert.FromBase64String(signed.Split('.')[0]);
                using var lease=JsonDocument.Parse(payload);
                var body=lease.RootElement.GetProperty("Lease");
                check(body.GetProperty("DeviceId").GetGuid()==device,"the second instance renews the original device lease");
            }
            await LoginAdmissionChecks.Run(database,crypto,firstApi,http,password,root,check);
        }
        finally
        {
            if(!replica.HasExited){replica.Kill(true);await replica.WaitForExitAsync();}
            await Task.WhenAll(stdout,stderr);
        }
    }
}
