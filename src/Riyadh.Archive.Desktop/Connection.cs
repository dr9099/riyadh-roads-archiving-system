using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Desktop;

public sealed record ConnectionSettings(string ServerBaseUri,string LeasePublicKey);
public sealed record SavedSession(string Token,UserProfile User,byte[] VaultKey,string? SignedLease,Guid DeviceId,DateTimeOffset LastObservedUtc);
public sealed record VerifiedBody(SessionLease Lease,long Generation);
public sealed class ServerConnection : IDisposable
{
    public static string Root => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"RiyadhRoadsArchive","Accounts");
    readonly HttpClient http;
    readonly ConnectionSettings config;
    public SavedSession? Session{get;private set;}
    public Guid DeviceId{get;}
    static readonly JsonSerializerOptions json=new(JsonSerializerDefaults.Web);
    public ServerConnection()
    {
        Directory.CreateDirectory(Root);
        var cfg=Path.Combine(AppContext.BaseDirectory,"client-config.json");
        config=File.Exists(cfg)?JsonSerializer.Deserialize<ConnectionSettings>(File.ReadAllText(cfg),json)??throw new InvalidDataException():new(Environment.GetEnvironmentVariable("RR_SERVER_BASE_URI")??"",Environment.GetEnvironmentVariable("RR_LEASE_PUBLIC_KEY")??"");
        if(!Uri.TryCreate(config.ServerBaseUri,UriKind.Absolute,out var address))throw new InvalidOperationException("إعداد اتصال التطبيق غير مكتمل. تواصل مع مسؤول النظام.");
        bool local=false;
#if DEBUG
        local=address.IsLoopback;
#endif
        if(address.Scheme!="https"&&!local)throw new InvalidOperationException("يتطلب النظام اتصالاً مشفراً مع الشركة.");
        if(string.IsNullOrWhiteSpace(config.LeasePublicKey))throw new InvalidOperationException("مفتاح التحقق من هوية السيرفر غير مضبوط.");
        var device=Path.Combine(Root,"device.id");if(!File.Exists(device))File.WriteAllText(device,Guid.NewGuid().ToString());DeviceId=Guid.Parse(File.ReadAllText(device));
        http=new(new HttpClientHandler{AllowAutoRedirect=false}){BaseAddress=new Uri(address.ToString().TrimEnd('/')+"/"),Timeout=TimeSpan.FromSeconds(30)};
        http.DefaultRequestHeaders.Add("X-Archive-Schema","3");
        var sessionFile=Path.Combine(Root,"session.bin");
        if(File.Exists(sessionFile))
        {
            try{Session=JsonSerializer.Deserialize<SavedSession>(DeviceKey.Transform(File.ReadAllBytes(sessionFile),false));if(Session!=null&&Session.DeviceId!=DeviceId)Session=null;if(Session?.SignedLease!=null)VerifyLease(Session.SignedLease,Session.User.Id);if(Session!=null)http.DefaultRequestHeaders.Authorization=new("Bearer",Session.Token);}
            catch(Exception ex)when(ex is CryptographicException or JsonException or InvalidDataException){Session=null;}
        }
    }
    public SessionLease VerifyLease(string signed,Guid user)
    {
        var parts=signed.Split('.');if(parts.Length!=2)throw new InvalidDataException("تصريح غير صالح.");
        var bytes=Convert.FromBase64String(parts[0]);using var ec=ECDsa.Create();ec.ImportSubjectPublicKeyInfo(Convert.FromBase64String(config.LeasePublicKey),out _);
        if(!ec.VerifyData(bytes,Convert.FromBase64String(parts[1]),HashAlgorithmName.SHA256))throw new CryptographicException("تعذر التحقق من تصريح السيرفر.");
        var body=JsonSerializer.Deserialize<VerifiedBody>(bytes)??throw new InvalidDataException();var lease=body.Lease;
        if(lease.UserId!=user||lease.DeviceId!=DeviceId||lease.ExpiresUtc-lease.VerifiedUtc>TimeSpan.FromHours(3)||lease.ExpiresUtc<=lease.VerifiedUtc)throw new InvalidDataException("تصريح لا يطابق الحساب أو الجهاز.");return lease;
    }
    public async Task<AuthResponse> Login(string identity,string password)
    {
        var response=await Send<AuthResponse>(HttpMethod.Post,"api/auth/login",new LoginRequest(identity,password,DeviceId));
        http.DefaultRequestHeaders.Authorization=new("Bearer",response.Token);
        var key=response.VaultKey==null?[]:Convert.FromBase64String(response.VaultKey);
        if(response.SignedLease!=null)VerifyLease(response.SignedLease,response.User.Id);
        Session=new(response.Token,response.User,key,response.SignedLease,DeviceId,DateTimeOffset.UtcNow);
        if(!response.User.MustChangePassword)Persist();return response;
    }
    public AccessPolicy Policy()
    {
        var s=Session??throw new UnauthorizedAccessException();if(s.User.Role!=AccountRole.Employee||s.SignedLease==null)throw new UnauthorizedAccessException();var lease=VerifyLease(s.SignedLease,s.User.Id);
        if(DateTimeOffset.UtcNow<s.LastObservedUtc.AddSeconds(-30)||DateTimeOffset.UtcNow<lease.VerifiedUtc.AddMinutes(-2))lease=lease with{ExpiresUtc=DateTimeOffset.MinValue};
        return new(lease);
    }
    public async Task<SessionLease> Renew()
    {
        var result=await Send<RenewResponse>(HttpMethod.Post,"api/session/renew",new{});var lease=VerifyLease(result.SignedLease,Session!.User.Id);Session=Session with{SignedLease=result.SignedLease,LastObservedUtc=DateTimeOffset.UtcNow};Persist();return lease;
    }
    public void Persist()
    {
        if(Session==null)return;var path=Path.Combine(Root,"session.bin");var tmp=path+".tmp";
        File.WriteAllBytes(tmp,DeviceKey.Transform(JsonSerializer.SerializeToUtf8Bytes(Session),true));File.Move(tmp,path,true);
    }
    public void ObserveClock(){if(Session!=null&&DateTimeOffset.UtcNow>Session.LastObservedUtc){Session=Session with{LastObservedUtc=DateTimeOffset.UtcNow};Persist();}}
    public async Task Logout()
    {
        try{await Send<object>(HttpMethod.Post,"api/auth/logout",new{});}finally{ClearSession();}
    }
    public void ClearSession(){Session=null;http.DefaultRequestHeaders.Authorization=null;var path=Path.Combine(Root,"session.bin");if(File.Exists(path))File.Delete(path);}
    public async Task<T> Send<T>(HttpMethod method,string route,object? body=null,CancellationToken cancel=default)
    {
        var kind = route.Trim('/') switch { "api/personal" => "personal", "api/history" => "history", "api/sync/document" => "document", _ => null };
        if (method == HttpMethod.Put && body != null && kind != null)
        {
            var encoded = JsonSerializer.SerializeToUtf8Bytes(body, json);
            if (encoded.Length > 3 * 1024 * 1024)
            {
                using var transport = await http.GetAsync("api/files/transport", cancel);
                if (transport.IsSuccessStatusCode && (await transport.Content.ReadFromJsonAsync<FileTransport>(json, cancel))?.Chunked == true)
                {
                    if (encoded.Length > 12 * 1024 * 1024) throw new InvalidDataException("بيانات المزامنة أكبر من الحد المسموح.");
                    var upload = await Stage(Guid.NewGuid(), encoded, cancel);
                    try
                    {
                        using var dispatched = await http.PostAsJsonAsync($"api/files/uploads/{upload}/dispatch/{kind}", new { }, cancel);
                        return await ReadResponse<T>(dispatched, cancel);
                    }
                    finally { await AbortUpload(upload); }
                }
                if (!transport.IsSuccessStatusCode && transport.StatusCode != HttpStatusCode.NotFound) throw await Failure(transport, "تعذر الاتصال بخدمة المزامنة.", cancel);
            }
        }
        using var request=new HttpRequestMessage(method,route);if(body!=null)request.Content=JsonContent.Create(body,options:json);using var response=await http.SendAsync(request,cancel);
        return await ReadResponse<T>(response, cancel);
    }
    static async Task<T> ReadResponse<T>(HttpResponseMessage response, CancellationToken cancel)
    {
        if(!response.IsSuccessStatusCode)
        {
            throw await Failure(response,"تعذر إتمام الاتصال بخدمة الشركة.",cancel);
        }
        if(response.StatusCode==HttpStatusCode.NoContent)return default!;
        return await response.Content.ReadFromJsonAsync<T>(json,cancel)??throw new InvalidDataException("استجابة غير مكتملة.");
    }
    async Task<Guid> Stage(Guid id, byte[] bytes, CancellationToken cancel = default)
    {
        var start = await Send<UploadStarted>(HttpMethod.Post, $"api/files/{id}/uploads", new { length = bytes.LongLength, sha256 = Convert.ToHexString(SHA256.HashData(bytes)) }, cancel);
        try
        {
            const int chunkSize = 1024 * 1024;
            for (int offset = 0, part = 0; offset < bytes.Length; offset += chunkSize, part++)
            {
                using var content = new ByteArrayContent(bytes, offset, Math.Min(chunkSize, bytes.Length - offset));
                using var chunk = await http.PutAsync($"api/files/uploads/{start.UploadId}/{part}", content, cancel);
                if (!chunk.IsSuccessStatusCode) throw await Failure(chunk, "تعذر رفع جزء من البيانات.", cancel);
            }
            return start.UploadId;
        }
        catch { await AbortUpload(start.UploadId); throw; }
    }
    async Task AbortUpload(Guid upload)
    {
        try { using var aborted = await http.DeleteAsync($"api/files/uploads/{upload}"); } catch (HttpRequestException) { } catch (TaskCanceledException) { }
    }
    public async Task Upload(Guid id,byte[] bytes)
    {
        using var transport = await http.GetAsync("api/files/transport");
        if (transport.IsSuccessStatusCode && (await transport.Content.ReadFromJsonAsync<FileTransport>(json))?.Chunked == true)
        {
            if (bytes.Length is <= 0 or > 70 * 1024 * 1024) throw new InvalidDataException("حجم المرفق غير صالح.");
            var upload = await Stage(id, bytes);
            try
            {
                await Send<object>(HttpMethod.Post, $"api/files/uploads/{upload}/complete", new { });
            }
            catch
            {
                await AbortUpload(upload);
                throw;
            }
            return;
        }
        if (!transport.IsSuccessStatusCode && transport.StatusCode != HttpStatusCode.NotFound) throw await Failure(transport, "تعذر التحقق من خدمة رفع المرفقات.");
        using var req=new HttpRequestMessage(HttpMethod.Put,"api/files/"+id){Content=new ByteArrayContent(bytes)};req.Headers.Add("X-Content-SHA256",Convert.ToHexString(SHA256.HashData(bytes)));using var response=await http.SendAsync(req);if(!response.IsSuccessStatusCode)throw await Failure(response,"تعذر رفع المرفق.");
    }
    public async Task<byte[]> Download(Guid id){using var response=await http.GetAsync("api/files/"+id);if(!response.IsSuccessStatusCode)throw await Failure(response,"تعذر تنزيل المرفق.");return await response.Content.ReadAsByteArrayAsync();}
    static async Task<ServerException> Failure(HttpResponseMessage response,string fallback,CancellationToken cancel=default)
    {
        string message=fallback;
        try { var error=await response.Content.ReadFromJsonAsync<ServiceFailure>(json,cancel);if(error!=null)message=error.UserMessage(fallback); }
        catch(JsonException) { }
        return new(response.StatusCode,message);
    }
    public void Dispose()=>http.Dispose();
    sealed record RenewResponse(string SignedLease,DateTimeOffset ServerUtc);
    sealed record FileTransport(bool Chunked);
    sealed record UploadStarted(Guid UploadId);
}
public sealed class ServerException(HttpStatusCode code,string message):Exception(message){public HttpStatusCode Status{get;}=code;}
