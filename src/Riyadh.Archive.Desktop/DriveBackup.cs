using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
namespace Riyadh.Archive.Desktop;
public sealed record DriveFile(string Id,string Name,DateTimeOffset ModifiedTime,long Size);
public sealed class DriveBackup:IDisposable
{
    readonly HttpClient http=new(new HttpClientHandler{AllowAutoRedirect=false}){Timeout=TimeSpan.FromMinutes(10)};readonly Guid user;readonly string clientId,clientSecret,tokenPath;Token? token;
    public DriveBackup(Guid user)
    {
        this.user=user;var path=Path.Combine(AppContext.BaseDirectory,"client-config.json");
        using var config=File.Exists(path)?JsonDocument.Parse(File.ReadAllText(path)):JsonDocument.Parse("{}");clientId=config.RootElement.TryGetProperty("GoogleClientId",out var id)?id.GetString()??"":"";clientSecret=config.RootElement.TryGetProperty("GoogleClientSecret",out var secret)?secret.GetString()??"":"";
        if(string.IsNullOrWhiteSpace(clientId))throw new InvalidOperationException("ربط Google Drive يحتاج إعداد تطبيق الشركة لدى Google. تواصل مع مسؤول النظام.");
        var directory=Path.Combine(ServerConnection.Root,user.ToString("N"));Directory.CreateDirectory(directory);tokenPath=Path.Combine(directory,"drive-token.bin");
        if(File.Exists(tokenPath))try{token=JsonSerializer.Deserialize<Token>(DeviceKey.Transform(File.ReadAllBytes(tokenPath),false));}catch(CryptographicException){}
    }
    static string Base64Url(byte[] bytes)=>Convert.ToBase64String(bytes).TrimEnd('=').Replace('+','-').Replace('/','_');
    void Save(){var temp=tokenPath+".tmp";File.WriteAllBytes(temp,DeviceKey.Transform(JsonSerializer.SerializeToUtf8Bytes(token),true));File.Move(temp,tokenPath,true);}
    public async Task Connect()
    {
        var probe=new TcpListener(IPAddress.Loopback,0);probe.Start();var port=((IPEndPoint)probe.LocalEndpoint).Port;probe.Stop();var redirect=$"http://127.0.0.1:{port}/";
        using var listener=new HttpListener();listener.Prefixes.Add(redirect);listener.Start();var verifier=Base64Url(RandomNumberGenerator.GetBytes(48));var state=Base64Url(RandomNumberGenerator.GetBytes(32));var challenge=Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var parameters=new Dictionary<string,string>{{"client_id",clientId},{"redirect_uri",redirect},{"response_type","code"},{"scope","https://www.googleapis.com/auth/drive.file"},{"code_challenge",challenge},{"code_challenge_method","S256"},{"state",state},{"access_type","offline"},{"prompt","consent select_account"}};
        var uri="https://accounts.google.com/o/oauth2/v2/auth?"+string.Join("&",parameters.Select(p=>Uri.EscapeDataString(p.Key)+"="+Uri.EscapeDataString(p.Value)));Process.Start(new ProcessStartInfo(uri){UseShellExecute=true});
        using var timeout=new CancellationTokenSource(TimeSpan.FromMinutes(5));var callback=await listener.GetContextAsync().WaitAsync(timeout.Token);
        bool valid=callback.Request.QueryString["state"]==state&&callback.Request.QueryString["code"] is {Length:>0};
        var page=Encoding.UTF8.GetBytes(valid?"Account authorization received. You can return to Riyadh Archive.":"Authorization was not accepted.");callback.Response.ContentType="text/plain; charset=utf-8";callback.Response.StatusCode=valid?200:400;await callback.Response.OutputStream.WriteAsync(page);callback.Response.Close();
        if(!valid)throw new InvalidOperationException("لم يكتمل تفويض Google. لم يتم ربط الحساب.");
        token=await Exchange(new(){{"grant_type","authorization_code"},{"code",callback.Request.QueryString["code"]!},{"redirect_uri",redirect},{"code_verifier",verifier}});Save();
    }
    async Task<Token> Exchange(Dictionary<string,string> fields)
    {
        fields["client_id"]=clientId;if(clientSecret.Length>0)fields["client_secret"]=clientSecret;using var response=await http.PostAsync("https://oauth2.googleapis.com/token",new FormUrlEncodedContent(fields));if(!response.IsSuccessStatusCode)throw new InvalidOperationException("تعذر تفويض Google. أعد ربط حساب التخزين.");
        var result=await response.Content.ReadFromJsonAsync<TokenResponse>()??throw new InvalidDataException();return new(result.AccessToken,result.RefreshToken??token?.RefreshToken??"",DateTimeOffset.UtcNow.AddSeconds(result.ExpiresIn));
    }
    async Task Authorize()
    {
        if(token==null)await Connect();if(token!.Expires<=DateTimeOffset.UtcNow.AddMinutes(2)){if(string.IsNullOrWhiteSpace(token.RefreshToken))await Connect();else{token=await Exchange(new(){{"grant_type","refresh_token"},{"refresh_token",token.RefreshToken}});Save();}}
        http.DefaultRequestHeaders.Authorization=new("Bearer",token!.AccessToken);
    }
    public async Task Upload(string path)
    {
        await Authorize();using var start=new HttpRequestMessage(HttpMethod.Post,"https://www.googleapis.com/upload/drive/v3/files?uploadType=resumable"){Content=JsonContent.Create(new{name=Path.GetFileName(path),mimeType="application/octet-stream",appProperties=new{rrUser=user.ToString()}})};
        start.Headers.Add("X-Upload-Content-Type","application/octet-stream");start.Headers.Add("X-Upload-Content-Length",new FileInfo(path).Length.ToString(System.Globalization.CultureInfo.InvariantCulture));using var response=await http.SendAsync(start);if(!response.IsSuccessStatusCode)throw new InvalidOperationException("تعذر بدء النسخ السحابي. تحقق من مساحة حساب Google.");var location=response.Headers.Location;
        if(location==null||location.Scheme!="https"||!location.Host.EndsWith(".googleapis.com",StringComparison.Ordinal))throw new InvalidDataException("عنوان رفع غير موثوق.");
        await using var stream=File.OpenRead(path);using var body=new StreamContent(stream);body.Headers.ContentType=new("application/octet-stream");using var upload=await http.PutAsync(location,body);if(!upload.IsSuccessStatusCode)throw new InvalidOperationException("لم يكتمل رفع النسخة. النسخة المحلية ما زالت محفوظة.");
    }
    public async Task<List<DriveFile>> List()
    {
        await Authorize();var rows=new List<DriveFile>();string? page=null;
        do{var q=Uri.EscapeDataString("trashed=false and appProperties has { key='rrUser' and value='"+user+"' }");using var response=await http.GetAsync("https://www.googleapis.com/drive/v3/files?q="+q+"&fields=nextPageToken,files(id,name,modifiedTime,size)&pageSize=100&orderBy=modifiedTime%20desc"+(page==null?"":"&pageToken="+Uri.EscapeDataString(page)));if(!response.IsSuccessStatusCode)throw new InvalidOperationException("تعذر قراءة النسخ السحابية.");var result=await response.Content.ReadFromJsonAsync<DriveList>();rows.AddRange(result!.Files);page=result.NextPageToken;}while(page!=null);return rows;
    }
    public async Task Download(DriveFile file,string path)
    {
        await Authorize();using var response=await http.GetAsync("https://www.googleapis.com/drive/v3/files/"+Uri.EscapeDataString(file.Id)+"?alt=media",HttpCompletionOption.ResponseHeadersRead);if(!response.IsSuccessStatusCode)throw new InvalidOperationException("تعذر تنزيل النسخة السحابية.");await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None);await response.Content.CopyToAsync(output);await output.FlushAsync();
    }
    public async Task Disconnect(){if(token!=null){using var response=await http.PostAsync("https://oauth2.googleapis.com/revoke",new FormUrlEncodedContent(new Dictionary<string,string>{{"token",token.RefreshToken.Length>0?token.RefreshToken:token.AccessToken}}));if(!response.IsSuccessStatusCode)throw new InvalidOperationException("تعذر إلغاء التفويض لدى Google. حاول عند عودة الاتصال.");}token=null;if(File.Exists(tokenPath))File.Delete(tokenPath);}
    public void Dispose()=>http.Dispose();
    sealed record Token(string AccessToken,string RefreshToken,DateTimeOffset Expires);
    sealed record TokenResponse([property:JsonPropertyName("access_token")]string AccessToken,[property:JsonPropertyName("refresh_token")]string? RefreshToken,[property:JsonPropertyName("expires_in")]int ExpiresIn);
    sealed record DriveList(List<DriveFile> Files,string? NextPageToken);
}
