using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

public sealed class ApiException(int status,string message):Exception(message){public int Status{get;}=status;}
public static class Secrets
{
    public static string Token()=>Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public static string Hash(string value)=>Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static string Password(string value)
    {
        if(value.Length<12||value.Length>128)throw new ApiException(400,"كلمة المرور يجب أن تكون بين 12 و128 حرفاً.");
        var salt=RandomNumberGenerator.GetBytes(16);var hash=Rfc2898DeriveBytes.Pbkdf2(value,salt,600000,HashAlgorithmName.SHA256,32);
        return Convert.ToBase64String(salt)+":"+Convert.ToBase64String(hash);
    }
    public static bool Verify(string value,string stored)
    {
        if(value.Length>128)return false;
        try{var parts=stored.Split(':');var hash=Rfc2898DeriveBytes.Pbkdf2(value,Convert.FromBase64String(parts[0]),600000,HashAlgorithmName.SHA256,32);return CryptographicOperations.FixedTimeEquals(hash,Convert.FromBase64String(parts[1]));}catch(FormatException){return false;}
    }
    public static string Phone(string value)
    {value=value.Trim().Replace(" ","").Replace("-","");if(!Regex.IsMatch(value,@"^\+[1-9][0-9]{7,14}$"))throw new ApiException(400,"أدخل رقم الهاتف بالصيغة الدولية، مثل +966…");return value;}
    public static string Email(string value)
    {value=value.Trim().ToLowerInvariant();if(value.Length>254||!System.Net.Mail.MailAddress.TryCreate(value,out var parsed)||parsed.Address!=value)throw new ApiException(400,"البريد الإلكتروني غير صالح.");return value;}
    public static string Field(string value,int max=250){value=value.Trim();if(value.Length==0||value.Length>max)throw new ApiException(400,"بيانات مطلوبة ناقصة أو أطول من المسموح.");return value;}
}
public sealed class ServerCrypto
{
    readonly byte[] key;readonly byte[] signing;
    public string PublicKey{get;}
    public ServerCrypto(IConfiguration config)
    {
        key=Convert.FromBase64String(config["RR_MASTER_KEY"]??throw new InvalidOperationException("RR_MASTER_KEY required."));
        signing=Convert.FromBase64String(config["RR_LEASE_PRIVATE_KEY"]??throw new InvalidOperationException("RR_LEASE_PRIVATE_KEY required."));
        if(key.Length!=32)throw new InvalidOperationException("Master key must be 32 bytes.");
        using var ec=ECDsa.Create();ec.ImportPkcs8PrivateKey(signing,out _);PublicKey=Convert.ToBase64String(ec.ExportSubjectPublicKeyInfo());
    }
    public byte[] Seal(byte[] input,string purpose)
    {var result=new byte[input.Length+28];RandomNumberGenerator.Fill(result.AsSpan(0,12));using var aes=new AesGcm(key,16);aes.Encrypt(result.AsSpan(0,12),input,result.AsSpan(28),result.AsSpan(12,16),Encoding.UTF8.GetBytes(purpose));return result;}
    public byte[] Open(byte[] data,string purpose)
    {if(data.Length<28)throw new CryptographicException();var result=new byte[data.Length-28];using var aes=new AesGcm(key,16);aes.Decrypt(data.AsSpan(0,12),data.AsSpan(28),data.AsSpan(12,16),result,Encoding.UTF8.GetBytes(purpose));return result;}
    public string Sign(SessionLease lease,long generation)
    {
        var payload=JsonSerializer.SerializeToUtf8Bytes(new LeaseBody(lease,generation));using var ec=ECDsa.Create();ec.ImportPkcs8PrivateKey(signing,out _);
        return Convert.ToBase64String(payload)+"."+Convert.ToBase64String(ec.SignData(payload,HashAlgorithmName.SHA256));
    }
    public string OtpHash(string phone,string purpose,string code)=>Convert.ToHexString(HMACSHA256.HashData(key,Encoding.UTF8.GetBytes(phone+"|"+purpose+"|"+code)));
    internal byte[] LoginBucket(short kind,string value) => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"RR/login-admission/v1/{kind}/{value}"));
}
public sealed record LeaseBody(SessionLease Lease,long Generation);
public sealed record Principal(Guid Id,Guid Device,AccountRole Role,bool Rotate,string SessionHash,string Csrf);
public sealed class IdentityService(Database database,ServerCrypto crypto,IConfiguration config)
{
    readonly string dummyHash=Secrets.Password(Secrets.Token());
    readonly SemaphoreSlim loginWorkers = new(Math.Clamp(Environment.ProcessorCount, 2, 8));
    public Principal Require(HttpContext context,params AccountRole[] roles)
    {
        var token=context.Request.Headers.Authorization.ToString();bool bearer=token.StartsWith("Bearer ",StringComparison.Ordinal);
        token=bearer?token[7..]:context.Request.Cookies["rr_session"]??"";
        if(token.Length!=64)throw new ApiException(401,"يلزم تسجيل الدخول.");
        using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT u.id,s.device,u.role,u.rotate,s.csrf FROM rr.sessions s JOIN rr.users u ON u.id=s.user_id WHERE s.hash=@h AND s.expires>now() AND u.disabled=false AND u.approval=1",("h",Secrets.Hash(token)));
        using var r=cmd.ExecuteReader();if(!r.Read())throw new ApiException(401,"انتهت الجلسة أو أُوقف الحساب.");
        var principal=new Principal(r.GetGuid(0),r.GetGuid(1),(AccountRole)r.GetInt32(2),r.GetBoolean(3),Secrets.Hash(token),r.GetString(4));
        r.Close();
        if(roles.Length>0&&!roles.Contains(principal.Role))throw new ApiException(403,"لا تملك صلاحية هذه العملية.");
        if(principal.Rotate && !context.Request.Path.Value!.EndsWith("change-password") && !context.Request.Path.Value.EndsWith("logout"))throw new ApiException(403,"يجب تغيير كلمة المرور أولاً.");
        if(!bearer && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {if(context.Request.Headers["X-CSRF"].ToString()!=principal.Csrf)throw new ApiException(403,"رمز حماية الطلب غير صحيح.");}
        using(var extend=Database.Cmd(db,"UPDATE rr.sessions SET expires=now()+interval '30 days' WHERE hash=@h AND expires<now()+interval '7 days'",("h",principal.SessionHash)))extend.ExecuteNonQuery();
        return principal;
    }
    public void RequireLease(Principal p,NpgsqlConnection db)
    {
        using var cmd=Database.Cmd(db,"SELECT count(*) FROM rr.leases WHERE user_id=@u AND device=@d AND expires>now()",("u",p.Id),("d",p.Device));
        if(Convert.ToInt64(cmd.ExecuteScalar())!=1)throw new ApiException(409,"يلزم تجديد تصريح العمل لهذا الجهاز.");
    }
    public async Task<string> GrantLeaseAsync(NpgsqlConnection db,Guid user,Guid device,AccountRole role,CancellationToken cancellation)
    {
        await using var cmd=Database.Cmd(db,"""
          INSERT INTO rr.leases(user_id,device,generation,verified,expires) VALUES(@u,@d,1,now(),now()+interval '3 hours')
          ON CONFLICT(user_id) DO UPDATE SET device=excluded.device,generation=rr.leases.generation+1,verified=now(),expires=now()+interval '3 hours'
          WHERE rr.leases.device=excluded.device OR rr.leases.expires<=now()
          RETURNING generation,verified,expires
          """,("u",user),("d",device));
        await using var r=await cmd.ExecuteReaderAsync(cancellation);
        if(!await r.ReadAsync(cancellation))throw new ApiException(409,"هناك جهاز آخر ما زال يحمل تصريح عمل. انتظر انتهاء تصريحه أو سلّم الجلسة منه.");
        return crypto.Sign(new(user,device,role,new DateTimeOffset(r.GetDateTime(1),TimeSpan.Zero),new DateTimeOffset(r.GetDateTime(2),TimeSpan.Zero)),r.GetInt64(0));
    }
    internal async Task<AuthResponse> LoginAsync(LoginRequest input,string login,HttpContext context,bool owner=false)
    {
        var cancellation=context.RequestAborted;
        // Bound password work and avoid holding a database connection while waiting for a worker.
        await loginWorkers.WaitAsync(cancellation);
        try { return await AcceptLoginAsync(input,login,context,owner,cancellation); }
        finally { loginWorkers.Release(); }
    }

    async Task<AuthResponse> AcceptLoginAsync(LoginRequest input,string login,HttpContext context,bool owner,CancellationToken cancellation)
    {
        await using var db=await database.ConnectAsync(cancellation);
        await using var tx=await db.BeginTransactionAsync(cancellation);
        await using var cmd=Database.Cmd(db,"SELECT id,name,phone,email,job,department,role,rotate,password,approval,disabled,vault_key FROM rr.users WHERE (role=2)=@owner AND (lower(email)=@i OR phone=@i) FOR UPDATE",("i",login),("owner",owner));
        UserProfile profile;byte[] key;
        await using(var r=await cmd.ExecuteReaderAsync(cancellation))
        {
            if(!await r.ReadAsync(cancellation)){Secrets.Verify(input.Password,dummyHash);throw new ApiException(401,"بيانات الدخول غير صحيحة أو الحساب غير متاح.");}
            if(!Secrets.Verify(input.Password,r.GetString(8))||r.GetInt32(9)!=1||r.GetBoolean(10))throw new ApiException(401,"بيانات الدخول غير صحيحة أو الحساب غير متاح.");
            profile=new(r.GetGuid(0),r.GetString(1),r.GetString(2),r.GetString(3),r.GetString(4),r.GetString(5),(AccountRole)r.GetInt32(6),r.GetBoolean(7));key=(byte[])r[11];
        }
        var lease=profile.Role==AccountRole.Employee&&!profile.MustChangePassword
            ? await GrantLeaseAsync(db,profile.Id,input.DeviceId,profile.Role,cancellation) : null;
        var token=Secrets.Token();var csrf=Secrets.Token();
        await using(var session=Database.Cmd(db,"INSERT INTO rr.sessions VALUES(@h,@u,@d,now()+interval '30 days',@c)",("h",Secrets.Hash(token)),("u",profile.Id),("d",input.DeviceId),("c",csrf)))
            await session.ExecuteNonQueryAsync(cancellation);
        await using(var audit=Database.Cmd(db,"INSERT INTO rr.activity(actor,action) VALUES(@actor,'login')",("actor",profile.Id)))
            await audit.ExecuteNonQueryAsync(cancellation);
        await tx.CommitAsync(cancellation);
        if(context.Request.Headers["X-Portal"]=="1")context.Response.Cookies.Append("rr_session",token,new CookieOptions{HttpOnly=true,Secure=context.Request.IsHttps,SameSite=SameSiteMode.Strict,Path="/",MaxAge=TimeSpan.FromDays(30)});
        context.Response.Headers["X-CSRF"]=csrf;
        return new(token,profile,lease,profile.Role==AccountRole.Employee&&!profile.MustChangePassword?Convert.ToBase64String(crypto.Open(key,"vault/"+profile.Id)):null,DateTimeOffset.UtcNow);
    }
    internal static string NormalizeLogin(LoginRequest input)
    {
        if (input.DeviceId == Guid.Empty) throw new ApiException(400, "معرف الجهاز مطلوب.");
        if (input.Identity is null || input.Identity.Length > 254 || input.Password is null || input.Password.Length is 0 or > 128)
            throw new ApiException(400, "تحقق من رقم الهاتف أو البريد الإلكتروني وكلمة المرور.");
        var identity = input.Identity.Trim().ToLowerInvariant();
        if (identity.Length == 0) throw new ApiException(400, "أدخل رقم الهاتف أو البريد الإلكتروني.");
        return identity.StartsWith('+') ? Secrets.Phone(identity) : identity;
    }
    public void Bootstrap()
    {
        var phone=config["RR_BOOTSTRAP_PHONE"];var email=config["RR_BOOTSTRAP_EMAIL"];var password=config["RR_BOOTSTRAP_PASSWORD"];
        if(phone==null||email==null||password==null)return;
        using var db=database.Connect();using var tx=db.BeginTransaction();using(var l=Database.Cmd(db,"SELECT pg_advisory_xact_lock(78235522)"))l.ExecuteNonQuery();
        using var exists=Database.Cmd(db,"SELECT count(*) FROM rr.users");if(Convert.ToInt64(exists.ExecuteScalar())!=0)return;
        Insert(db,Guid.NewGuid(),Secrets.Phone(phone),Secrets.Email(email),"مدير النظام","إدارة النظام","الإدارة",Secrets.Password(password),AccountRole.Administrator,1,true,crypto);
        tx.Commit();
    }
    public static void Insert(NpgsqlConnection db,Guid id,string phone,string email,string name,string job,string department,string password,AccountRole role,int approval,bool rotate,ServerCrypto crypto)
    {
        using var cmd=Database.Cmd(db,"INSERT INTO rr.users(id,phone,email,name,job,department,password,role,approval,rotate,vault_key) VALUES(@id,@p,@e,@n,@j,@d,@h,@r,@a,@rot,@key)",("id",id),("p",phone),("e",email),("n",name),("j",job),("d",department),("h",password),("r",(int)role),("a",approval),("rot",rotate),("key",crypto.Seal(RandomNumberGenerator.GetBytes(32),"vault/"+id)));cmd.ExecuteNonQuery();
    }
}
