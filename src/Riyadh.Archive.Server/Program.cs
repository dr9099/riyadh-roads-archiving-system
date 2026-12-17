using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

if(args.SequenceEqual(new[]{"--verify-restore"})){Environment.ExitCode=await RestoreVerifier.Run();return;}
var builder=WebApplication.CreateBuilder(args);
var vercel = builder.Configuration["RR_HOSTING"] == "vercel";
var cloudFiles = builder.Configuration["RR_FILE_STORAGE"] == "postgres";
if (vercel && !cloudFiles) throw new InvalidOperationException("Vercel requires RR_FILE_STORAGE=postgres; local files are not durable.");
if (vercel && (builder.Configuration["CRON_SECRET"]?.Length ?? 0) < 32) throw new InvalidOperationException("Vercel requires a CRON_SECRET of at least 32 characters.");
if (vercel)
{
    var port = builder.Configuration["PORT"] ?? "8080";
    if (!int.TryParse(port, out var parsedPort) || parsedPort is < 1 or > 65535) throw new InvalidOperationException("Invalid PORT.");
    builder.WebHost.UseUrls($"http://0.0.0.0:{parsedPort}");
    // Vercel is the only public ingress for this deployment; trust its final proxy hop.
    builder.Services.Configure<ForwardedHeadersOptions>(o => { o.KnownIPNetworks.Clear(); o.KnownProxies.Clear(); o.ForwardLimit = 1; });
}
// Suppress framework request-path logging; the private portal route is a deployment secret.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.Configure<ForwardedHeadersOptions>(o=>{o.ForwardedHeaders=ForwardedHeaders.XForwardedFor|ForwardedHeaders.XForwardedProto;foreach(var ip in (builder.Configuration["RR_TRUSTED_PROXIES"]??"").Split(',',StringSplitOptions.RemoveEmptyEntries))o.KnownProxies.Add(System.Net.IPAddress.Parse(ip.Trim()));});
builder.WebHost.ConfigureKestrel(o=>o.Limits.MaxRequestBodySize=90*1024*1024);
builder.Services.AddSingleton<Database>();builder.Services.AddSingleton<ServerCrypto>();builder.Services.AddSingleton<IdentityService>();builder.Services.AddSingleton<PhoneVerification>();
builder.Services.AddSingleton<LoginAdmission>();
if (!vercel) builder.Services.AddHostedService(services => services.GetRequiredService<LoginAdmission>());
builder.Services.AddHttpClient("whatsapp",c=>c.Timeout=TimeSpan.FromSeconds(20));
builder.Services.AddRateLimiter(o=>
{
 o.RejectionStatusCode=429;
 o.GlobalLimiter=PartitionedRateLimiter.Create<HttpContext,string>(c=>RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new(){PermitLimit=6000,Window=TimeSpan.FromMinutes(1),QueueLimit=0}));
 o.AddPolicy("auth",c=>RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new(){PermitLimit=10,Window=TimeSpan.FromMinutes(1),QueueLimit=0}));
 // The database enforces the shared lower limit. This local guard also covers malformed requests.
 o.AddPolicy("login-ingress",c=>RateLimitPartition.GetFixedWindowLimiter(c.Connection.RemoteIpAddress?.ToString()??"unknown",_=>new(){PermitLimit=180,Window=TimeSpan.FromMinutes(1),QueueLimit=0}));
});
var app=builder.Build();
var configuration=app.Configuration;var database=app.Services.GetRequiredService<Database>();var crypto=app.Services.GetRequiredService<ServerCrypto>();
var identity=app.Services.GetRequiredService<IdentityService>();
var loginBodyLimit = new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4096);
var oldPortalAssets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
{ "/owner.html", "/owner.html.gz", "/owner.html.br", "/portal.js", "/portal.js.gz", "/portal.js.br" };
var supportJournal=new SupportJournal();
var ownerPath=configuration["RR_OWNER_PATH"]??throw new InvalidOperationException("RR_OWNER_PATH must be a random private route segment.");
if(!System.Text.RegularExpressions.Regex.IsMatch(ownerPath,"^[A-Za-z0-9_-]{24,80}$"))throw new InvalidOperationException("Owner route must be 24–80 random URL-safe characters.");
var fileRoot=Path.GetFullPath(configuration["RR_FILE_ROOT"]??"data/files");if (!cloudFiles) Directory.CreateDirectory(fileRoot);
database.Migrate();identity.Bootstrap();
// The owner password is provisioned exclusively from the deployment secret.
var ownerPassword=configuration["RR_OWNER_PASSWORD"]??throw new InvalidOperationException("RR_OWNER_PASSWORD required.");
using(var db=database.Connect())
using(var tx=db.BeginTransaction())
{
 using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(78235523)"))gate.ExecuteNonQuery();
 using var existing=Database.Cmd(db,"SELECT id FROM rr.users WHERE role=2 LIMIT 1");var ownerId=existing.ExecuteScalar();
 if(ownerId==null)IdentityService.Insert(db,Guid.NewGuid(),"+999000000001","owner@system.invalid","مالك النظام","المالك","النظام",Secrets.Password(ownerPassword),AccountRole.Owner,1,false,crypto);
 else
 {
  using var current=Database.Cmd(db,"SELECT password FROM rr.users WHERE id=@id",("id",(Guid)ownerId));
  if(!Secrets.Verify(ownerPassword,(string)current.ExecuteScalar()!))
  {
   using var update=Database.Cmd(db,"UPDATE rr.users SET password=@p WHERE id=@id",("p",Secrets.Password(ownerPassword)),("id",(Guid)ownerId));update.ExecuteNonQuery();
   using var revoke=Database.Cmd(db,"DELETE FROM rr.sessions WHERE user_id=@id",("id",(Guid)ownerId));revoke.ExecuteNonQuery();
  }
 }
 tx.Commit();
}
app.UseForwardedHeaders();
app.Use(async(context,next)=>
{
 context.Response.Headers["X-Content-Type-Options"]="nosniff";context.Response.Headers["Referrer-Policy"]="no-referrer";context.Response.Headers["X-Frame-Options"]="DENY";
 if(oldPortalAssets.Contains(context.Request.Path.Value??"")){context.Response.StatusCode=404;return;}
 context.Response.Headers["Content-Security-Policy"]="default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
 if(context.Request.Path.StartsWithSegments("/api")||context.Request.Path.StartsWithSegments("/"+ownerPath))context.Response.Headers.CacheControl="no-store";
 if(!app.Environment.IsDevelopment()&&!context.Request.IsHttps){context.Response.StatusCode=400;await context.Response.WriteAsJsonAsync(new{error="HTTPS required"});return;}
 try{await next();}catch(ApiException ex){if(!context.Response.HasStarted){context.Response.StatusCode=ex.Status;await context.Response.WriteAsJsonAsync(new{error=ex.Message});}}
 catch(PostgresException ex)when(ex.SqlState=="23505"){context.Response.StatusCode=409;await context.Response.WriteAsJsonAsync(new{error="السجل موجود بالفعل أو تعارضت العملية."});}
 catch(OperationCanceledException)when(context.RequestAborted.IsCancellationRequested){context.Abort();}
 catch(Exception ex){var incident=supportJournal.Record(ex);app.Logger.LogError("Request failed: {Category}; trace {Trace}",incident.Category,incident.Trace);if(!context.Response.HasStarted){context.Response.StatusCode=500;await context.Response.WriteAsJsonAsync(new{error="تعذر إتمام العملية. أعد المحاولة أو تواصل مع الدعم.",trace=incident.Trace});}else context.Abort();}
});
app.UseRateLimiter();app.UseDefaultFiles();app.UseStaticFiles();
app.MapGet("/health/live",()=>Results.Ok(new{status="alive"}));
app.MapGet("/health/ready",()=>{using var db=database.Connect();return Results.Ok(new{status="ready"});});
CloudFiles.Map(app, database, identity, crypto, cloudFiles);
if (vercel) app.MapGet("/api/internal/cleanup", (HttpContext c) =>
{
 var secret=configuration["CRON_SECRET"];
 if(string.IsNullOrWhiteSpace(secret)||secret.Length<32||!CryptographicOperations.FixedTimeEquals(
     SHA256.HashData(Encoding.UTF8.GetBytes(c.Request.Headers.Authorization.ToString())),
     SHA256.HashData(Encoding.UTF8.GetBytes("Bearer "+secret))))return Results.Unauthorized();
 using var db=database.Connect();
 using var cleanup=Database.Cmd(db,"DELETE FROM rr.file_uploads WHERE id IN (SELECT id FROM rr.file_uploads WHERE NOT ready AND expires<now() LIMIT 1000); DELETE FROM rr.login_admission WHERE (kind,bucket) IN (SELECT kind,bucket FROM rr.login_admission WHERE expires_at<now() LIMIT 10000)");
 cleanup.ExecuteNonQuery();return Results.Ok(new{status="cleaned"});
});
app.MapGet("/download",()=>
{
 var external=configuration["RR_DOWNLOAD_URL"];
 if(!string.IsNullOrWhiteSpace(external))
 {
  if(!Uri.TryCreate(external,UriKind.Absolute,out var url)||url.Scheme!="https")return Results.Problem("Invalid download URL.",statusCode:503);
  return Results.Redirect(url.AbsoluteUri);
 }
 var path=configuration["RR_DOWNLOAD_FILE"];
 if(string.IsNullOrWhiteSpace(path)||!File.Exists(path))return Results.Problem("لم تُنشر حزمة التطبيق المعتمدة بعد. تواصل مع مسؤول النظام.",statusCode:503);
 return Results.File(Path.GetFullPath(path),"application/zip","RiyadhRoadsArchive-Windows.zip",enableRangeProcessing:true);
});
app.MapPost("/api/auth/login",async(LoginRequest input,HttpContext c,LoginAdmission admission)=>
{
    var login=IdentityService.NormalizeLogin(input);
    await admission.AdmitAsync(login,c);
    return await identity.LoginAsync(input,login,c);
}).WithMetadata(loginBodyLimit).RequireRateLimiting("login-ingress");
app.MapPost("/api/auth/otp",(OtpRequest input,PhoneVerification v,CancellationToken ct)=>v.Start(input,ct)).RequireRateLimiting("auth");
app.MapPost("/api/auth/verify",(OtpVerify input,PhoneVerification v)=>v.Verify(input)).RequireRateLimiting("auth");
app.MapPost("/api/auth/register",(RegisterRequest input)=>
{
 if(configuration["RR_REGISTRATION_MODE"]!="whatsapp")throw new ApiException(503,"إنشاء الحساب يتطلب دعوة من الأدمن. حدّث التطبيق.");
 var phone=Secrets.Phone(input.Phone);var email=Secrets.Email(input.Email);var password=Secrets.Password(input.Password);using var db=database.Connect();using var tx=db.BeginTransaction();
 if(PhoneVerification.Consume(db,input.VerificationTicket,"register")!=phone)throw new ApiException(400,"رقم الهاتف لا يطابق التحقق.");
 var id=Guid.NewGuid();IdentityService.Insert(db,id,phone,email,Secrets.Field(input.Name),Secrets.Field(input.Job),Secrets.Field(input.Department),password,AccountRole.Employee,0,false,crypto);Database.Audit(db,id,"registration_pending");tx.Commit();return Results.Accepted(value:new{message="تم تقديم الطلب. انتظر موافقة الأدمن قبل الدخول."});
}).RequireRateLimiting("auth");
app.MapPost("/api/auth/reset",(PasswordReset input)=>
{
 if(configuration["RR_REGISTRATION_MODE"]!="whatsapp")throw new ApiException(503,"اطلب كلمة مرور مؤقتة من الأدمن.");
 var hash=Secrets.Password(input.NewPassword);using var db=database.Connect();using var tx=db.BeginTransaction();var phone=PhoneVerification.Consume(db,input.Ticket,"reset");
 using var update=Database.Cmd(db,"UPDATE rr.users SET password=@p,rotate=false WHERE phone=@phone AND role<>2 RETURNING id",("p",hash),("phone",phone));var id=update.ExecuteScalar();
 if(id is Guid user){using var revoke=Database.Cmd(db,"DELETE FROM rr.sessions WHERE user_id=@id",("id",user));revoke.ExecuteNonQuery();Database.Audit(db,user,"password_reset");}tx.Commit();return Results.Ok(new{message="تمت معالجة طلب إعادة التعيين. سجّل الدخول بكلمة المرور الجديدة."});
}).RequireRateLimiting("auth");
app.MapPost("/api/auth/change-password",(PasswordChange input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);var next=Secrets.Password(input.NewPassword);using var db=database.Connect();using var tx=db.BeginTransaction();
 using(var old=Database.Cmd(db,"SELECT password FROM rr.users WHERE id=@id FOR UPDATE",("id",p.Id)))if(!Secrets.Verify(input.OldPassword,(string)old.ExecuteScalar()!))throw new ApiException(400,"كلمة المرور الحالية غير صحيحة.");
 if(p.Role==AccountRole.Administrator&&p.Rotate){var email=Secrets.Email(input.NewIdentity??"");using var login=Database.Cmd(db,"UPDATE rr.users SET email=@e WHERE id=@id",("e",email),("id",p.Id));login.ExecuteNonQuery();}
 using(var change=Database.Cmd(db,"UPDATE rr.users SET password=@p,rotate=false WHERE id=@id",("p",next),("id",p.Id)))change.ExecuteNonQuery();
 using(var revoke=Database.Cmd(db,"DELETE FROM rr.sessions WHERE user_id=@id",("id",p.Id)))revoke.ExecuteNonQuery();Database.Audit(db,p.Id,"password_changed");tx.Commit();return Results.Ok(new{message="تم تغيير كلمة المرور. سجّل الدخول مجدداً."});
});
app.MapPost("/api/auth/logout",(HttpContext c)=>
{
 var p=identity.Require(c);using var db=database.Connect();using var tx=db.BeginTransaction();
 using(var cmd=Database.Cmd(db,"DELETE FROM rr.sessions WHERE hash=@h",("h",p.SessionHash)))cmd.ExecuteNonQuery();
 using(var lease=Database.Cmd(db,"UPDATE rr.leases SET expires=now() WHERE user_id=@u AND device=@d",("u",p.Id),("d",p.Device)))lease.ExecuteNonQuery();Database.Audit(db,p.Id,"logout");tx.Commit();c.Response.Cookies.Delete("rr_session");return Results.NoContent();
});
app.MapPost("/api/profile",(ProfileChange input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);using var db=database.Connect();using var tx=db.BeginTransaction();
 using(var old=Database.Cmd(db,"SELECT password FROM rr.users WHERE id=@id FOR UPDATE",("id",p.Id)))if(!Secrets.Verify(input.Password,(string)old.ExecuteScalar()!))throw new ApiException(403,"كلمة المرور الحالية غير صحيحة.");
 var email=Secrets.Email(input.Email);using(var change=Database.Cmd(db,"UPDATE rr.users SET email=@e WHERE id=@id",("e",email),("id",p.Id)))change.ExecuteNonQuery();
 if(!string.IsNullOrWhiteSpace(input.PhoneTicket)){var phone=PhoneVerification.Consume(db,input.PhoneTicket,"change-phone");using var change=Database.Cmd(db,"UPDATE rr.users SET phone=@p WHERE id=@id",("p",phone),("id",p.Id));change.ExecuteNonQuery();}
 Database.Audit(db,p.Id,"profile_updated");tx.Commit();return Results.NoContent();
});
app.MapPost("/api/session/renew",async(HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee);var cancellation=c.RequestAborted;
 await using var db=await database.ConnectAsync(cancellation);
 await using var tx=await db.BeginTransactionAsync(cancellation);
 var lease=await identity.GrantLeaseAsync(db,p.Id,p.Device,p.Role,cancellation);
 await using(var extend=Database.Cmd(db,"UPDATE rr.sessions SET expires=now()+interval '30 days' WHERE hash=@h",("h",p.SessionHash)))
     await extend.ExecuteNonQueryAsync(cancellation);
 await tx.CommitAsync(cancellation);
 return Results.Ok(new{signedLease=lease,serverUtc=DateTimeOffset.UtcNow});
});
CatalogEndpoints.Map(app,database,identity);
app.MapPut("/api/sync/document",(SyncPut input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee);if(input.Metadata.UserId!=p.Id||input.Metadata.Id!=input.DocumentId||input.OperationId==Guid.Empty||input.EncryptedPayload.Length>4*1024*1024)throw new ApiException(400,"بيانات المزامنة غير صالحة.");
 using var db=database.Connect();using var tx=db.BeginTransaction();identity.RequireLease(p,db);
 using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(hashtext(@k))",("k",p.Id+"/"+input.DocumentId)))gate.ExecuteNonQuery();
 var hash=Secrets.Hash(JsonSerializer.Serialize(new{input.DocumentId,input.ExpectedServerRevision,input.LocalRevision,input.EncryptedPayload,input.Metadata,CatalogIds=input.CatalogIds.Distinct().Order().ToArray()}));
 if(input.SchemaVersion is <1 or >3||input.ClientSchemaVersion is <1 or >3||input.SchemaVersion>input.ClientSchemaVersion)throw new ApiException(400,"صيغة مستند غير مدعومة.");
 if(input.SchemaVersion>1)hash=Secrets.Hash(hash+"/schema/"+input.SchemaVersion);
 using(var receipt=Database.Cmd(db,"SELECT hash,result FROM rr.receipts WHERE user_id=@u AND operation=@o",("u",p.Id),("o",input.OperationId)))using(var r=receipt.ExecuteReader())if(r.Read()){if(r.GetString(0)!=hash)throw new ApiException(409,"معرف العملية مستخدم لمحتوى مختلف.");return Database.ReadJson<SyncResult>(r.GetString(1));}
 long current;using(var q=Database.Cmd(db,"SELECT revision FROM rr.documents WHERE user_id=@u AND id=@id",("u",p.Id),("id",input.DocumentId)))current=Convert.ToInt64(q.ExecuteScalar()??0L);
 if(current!=input.ExpectedServerRevision)throw new ApiException(409,"توجد نسخة أحدث على السيرفر. يلزم حسم التعارض قبل الرفع.");
 using(var format=Database.Cmd(db,"SELECT version FROM rr.document_formats WHERE user_id=@u AND id=@id",("u",p.Id),("id",input.DocumentId)))if(Convert.ToInt32(format.ExecuteScalar()??1)>input.ClientSchemaVersion)throw new ApiException(426,"هذا المستند يحتوي تخصيصات تحتاج تحديث التطبيق قبل تعديله. النسخة الموجودة على السيرفر لم تتغير.");
 var result=new SyncResult(input.DocumentId,current+1,input.LocalRevision);
 using(var version=Database.Cmd(db,"INSERT INTO rr.document_versions SELECT user_id,id,revision,payload,metadata,updated FROM rr.documents WHERE user_id=@u AND id=@id ON CONFLICT DO NOTHING",("u",p.Id),("id",input.DocumentId)))version.ExecuteNonQuery();
 using(var cmd=Database.Cmd(db,"INSERT INTO rr.documents VALUES(@u,@id,@r,@p,@m,now()) ON CONFLICT(user_id,id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload,metadata=excluded.metadata,updated=now()",("u",p.Id),("id",input.DocumentId),("r",result.ServerRevision),("p",input.EncryptedPayload),("m",JsonSerializer.Serialize(input.Metadata))))cmd.ExecuteNonQuery();
 using(var format=Database.Cmd(db,"INSERT INTO rr.document_formats VALUES(@u,@id,@v) ON CONFLICT(user_id,id) DO UPDATE SET version=greatest(rr.document_formats.version,excluded.version)",("u",p.Id),("id",input.DocumentId),("v",input.SchemaVersion)))format.ExecuteNonQuery();
 foreach(var id in input.CatalogIds.Distinct()){using var used=Database.Cmd(db,"UPDATE rr.catalog SET used=true WHERE id=@id",("id",id));used.ExecuteNonQuery();}
 using(var receipt=Database.Cmd(db,"INSERT INTO rr.receipts VALUES(@u,@o,@h,@r)",("u",p.Id),("o",input.OperationId),("h",hash),("r",JsonSerializer.Serialize(result))))receipt.ExecuteNonQuery();Database.Audit(db,p.Id,"document_synced",input.DocumentId);tx.Commit();return result;
});
app.MapGet("/api/sync/documents",(HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee);var offset=int.TryParse(c.Request.Query["offset"],out var n)?Math.Max(0,n):0;using var db=database.Connect();CheckDocumentFormat(c,db,p.Id);using var cmd=Database.Cmd(db,"SELECT id,revision,payload,updated FROM rr.documents WHERE user_id=@u ORDER BY id LIMIT 100 OFFSET @o",("u",p.Id),("o",offset));using var r=cmd.ExecuteReader();var docs=new List<RemoteDocument>();while(r.Read())docs.Add(new(r.GetGuid(0),r.GetInt64(1),r.GetString(2),new DateTimeOffset(r.GetDateTime(3),TimeSpan.Zero)));return docs;
});
app.MapGet("/api/sync/documents/{id:guid}",(Guid id,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee);using var db=database.Connect();CheckDocumentFormat(c,db,p.Id,id);using var cmd=Database.Cmd(db,"SELECT revision,payload,updated FROM rr.documents WHERE user_id=@u AND id=@id",("u",p.Id),("id",id));using var r=cmd.ExecuteReader();if(!r.Read())throw new ApiException(404,"المستند غير موجود.");return new RemoteDocument(id,r.GetInt64(0),r.GetString(1),new DateTimeOffset(r.GetDateTime(2),TimeSpan.Zero));
});
app.MapPut("/api/files/{id:guid}",async(Guid id,HttpContext c)=>
{
 if(cloudFiles)throw new ApiException(426,"حدّث تطبيق الشركة لاستخدام رفع المرفقات المجزّأ.");
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);using(var db=database.Connect()){if(p.Role==AccountRole.Employee)identity.RequireLease(p,db);}
 var directory=Path.Combine(fileRoot,p.Id.ToString("N"));Directory.CreateDirectory(directory);var destination=Path.Combine(directory,id.ToString("N"));var staging=destination+"."+Guid.NewGuid().ToString("N")+".tmp";
 long length=0;string hash;
 try
 {
  (length,hash)=await FileTransfer.Store(c.Request.Body,staging,crypto,p.Id,id,c.RequestAborted);
  if(length==0)throw new ApiException(400,"ملف فارغ.");if(c.Request.Headers["X-Content-SHA256"].ToString()!=hash)throw new ApiException(400,"فشل التحقق من سلامة الملف.");
  using var db=database.Connect();using var tx=db.BeginTransaction();using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(hashtext(@id))",("id","file/"+id)))gate.ExecuteNonQuery();using(var existing=Database.Cmd(db,"SELECT owner,sha256 FROM rr.files WHERE id=@id FOR UPDATE",("id",id)))using(var r=existing.ExecuteReader())if(r.Read()){if(r.GetGuid(0)!=p.Id||r.GetString(1)!=hash)throw new ApiException(409,"معرف مرفق مستخدم لمحتوى آخر.");}
  File.Move(staging,destination,true);using(var cmd=Database.Cmd(db,"INSERT INTO rr.files(id,owner,sha256,length,ready) VALUES(@id,@u,@h,@l,true) ON CONFLICT(id) DO UPDATE SET ready=true",("id",id),("u",p.Id),("h",hash),("l",length)))cmd.ExecuteNonQuery();tx.Commit();return Results.Ok(new{id,hash,length});
 }
 finally{if(File.Exists(staging))File.Delete(staging);}
});
app.MapGet("/api/files/{id:guid}",(Guid id,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT owner,length,sha256 FROM rr.files WHERE id=@id AND ready=true AND (owner=@u OR recipient=@u)",("id",id),("u",p.Id));using var reader=cmd.ExecuteReader();if(!reader.Read())throw new ApiException(404,"المرفق غير موجود.");var user=reader.GetGuid(0);var length=reader.GetInt64(1);var hash=reader.GetString(2);reader.Close();c.Response.ContentLength=length;
 var durable=CloudFiles.Download(database,crypto,id,user,length,hash,c.RequestAborted);if(durable!=null){c.Response.ContentLength=null;return durable;}
 if(cloudFiles)throw new ApiException(503,"هذا المرفق يحتاج نقل التخزين القديم إلى قاعدة البيانات.");
 return Results.Stream(stream=>FileTransfer.Read(Path.Combine(fileRoot,user.ToString("N"),id.ToString("N")),stream,crypto,user,id,length,hash,c.RequestAborted),"application/octet-stream");
});
app.MapGet("/api/admin/documents",(HttpContext c)=>{identity.Require(c,AccountRole.Administrator);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT metadata FROM rr.documents ORDER BY updated DESC LIMIT 1000");using var r=cmd.ExecuteReader();var rows=new List<DocumentMetadata>();while(r.Read())rows.Add(Database.ReadJson<DocumentMetadata>(r.GetString(0)));return rows;});
app.MapGet("/api/admin/users",(HttpContext c)=>Users(c,false));
app.MapGet("/api/admin/activity",(HttpContext c)=>Activity(c,false));
app.MapPost("/api/admin/users/{id:guid}/decision",(Guid id,UserDecision input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Administrator);using var db=database.Connect();using var tx=db.BeginTransaction();using var cmd=Database.Cmd(db,"UPDATE rr.users SET approval=@a,admin_note=@n WHERE id=@id AND role=0",("a",input.Accept?1:2),("n",input.Note[..Math.Min(input.Note.Length,2000)]),("id",id));if(cmd.ExecuteNonQuery()!=1)throw new ApiException(404,"الموظف غير موجود.");Database.Audit(db,p.Id,input.Accept?"registration_accepted":"registration_rejected",id);tx.Commit();return Results.NoContent();
});
app.MapPost("/api/admin/users/{id:guid}/enabled",(Guid id,EnabledRequest input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Administrator);using var db=database.Connect();using var tx=db.BeginTransaction();using var cmd=Database.Cmd(db,"UPDATE rr.users SET disabled=@d WHERE id=@id AND role=0",("d",!input.Enabled),("id",id));if(cmd.ExecuteNonQuery()!=1)throw new ApiException(404,"الموظف غير موجود.");Database.Audit(db,p.Id,input.Enabled?"account_enabled":"account_disabled",id);tx.Commit();return Results.NoContent();
});
app.MapGet("/api/chat/{other:guid}",(Guid other,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);CheckChatPair(p,other);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT id,body FROM rr.chat WHERE (sender=@u AND recipient=@o) OR (sender=@o AND recipient=@u) ORDER BY at DESC LIMIT 100",("u",p.Id),("o",other));using var r=cmd.ExecuteReader();var rows=new List<ChatMessage>();while(r.Read())rows.Add(JsonSerializer.Deserialize<ChatMessage>(crypto.Open((byte[])r[1],"chat/"+r.GetGuid(0)))!);return rows.OrderBy(x=>x.AtUtc);
});
app.MapGet("/api/chat/contacts",(HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT id,name FROM rr.users WHERE role=@r AND approval=1 AND disabled=false",("r",p.Role==AccountRole.Employee?1:0));using var r=cmd.ExecuteReader();var rows=new List<object>();while(r.Read())rows.Add(new{id=r.GetGuid(0),name=r.GetString(1)});return rows;
});
app.MapPost("/api/chat",(SendChat input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Employee,AccountRole.Administrator);CheckChatPair(p,input.Recipient);if(input.Text.Length>8000||string.IsNullOrWhiteSpace(input.Text)&&input.FileId==null)throw new ApiException(400,"رسالة فارغة أو طويلة.");using var db=database.Connect();using var tx=db.BeginTransaction();if(p.Role==AccountRole.Employee)identity.RequireLease(p,db);
 if(input.FileId is string fileId){if(!Guid.TryParse(fileId,out var file))throw new ApiException(400,"معرف الملف غير صالح.");using var attach=Database.Cmd(db,"UPDATE rr.files SET recipient=@r WHERE id=@id AND owner=@u AND ready=true AND (recipient IS NULL OR recipient=@r)",("r",input.Recipient),("id",file),("u",p.Id));if(attach.ExecuteNonQuery()!=1)throw new ApiException(403,"لا يمكن إرفاق هذا الملف.");}
 var message=new ChatMessage(Guid.NewGuid(),p.Id,input.Recipient,input.Text,DateTimeOffset.UtcNow,input.FileId,input.FileName);using(var cmd=Database.Cmd(db,"INSERT INTO rr.chat(id,sender,recipient,body) VALUES(@id,@s,@r,@b)",("id",message.Id),("s",p.Id),("r",input.Recipient),("b",crypto.Seal(JsonSerializer.SerializeToUtf8Bytes(message),"chat/"+message.Id))))cmd.ExecuteNonQuery();Database.Audit(db,p.Id,"chat_sent");tx.Commit();return message;
});
app.MapGet("/api/settings",(HttpContext c)=>{identity.Require(c,AccountRole.Employee,AccountRole.Administrator);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT name,value FROM rr.settings");using var r=cmd.ExecuteReader();var dict=new Dictionary<string,string>();while(r.Read())dict[r.GetString(0)]=r.GetString(1);return dict;});
app.MapPut("/api/admin/settings/{name}",(string name,SettingRequest input,HttpContext c)=>{var p=identity.Require(c,AccountRole.Administrator);if(name=="templates")throw new ApiException(400,"استخدم شاشة قوالب النماذج لتحديث القوالب بأمان.");if(name.Length>80||input.Value.Length>500000)throw new ApiException(400,"حجم الإعداد غير صالح.");using var db=database.Connect();using var cmd=Database.Cmd(db,"INSERT INTO rr.settings VALUES(@n,@v) ON CONFLICT(name) DO UPDATE SET value=excluded.value",("n",name),("v",input.Value));cmd.ExecuteNonQuery();Database.Audit(db,p.Id,"settings_updated");return Results.NoContent();});
app.MapGet("/"+ownerPath,(HttpContext c)=>
{
    c.Response.Headers["X-Robots-Tag"]="noindex, nofollow";
    var asset=c.Request.Query["asset"].ToString();
    if(asset is not ("" or "portal"))return Results.NotFound();
    var isScript=asset=="portal";
    var resource=typeof(Database).Assembly.GetManifestResourceStream(isScript?"Riyadh.Owner.portal.js":"Riyadh.Owner.index.html")
        ?? throw new InvalidOperationException("Owner portal resource missing from build.");
    return Results.File(resource,isScript?"text/javascript; charset=utf-8":"text/html; charset=utf-8");
});
app.MapPost("/"+ownerPath+"/login",(OwnerLogin input,HttpContext c)=>
{
    var request=new LoginRequest("owner@system.invalid",input.Password,input.DeviceId);
    return identity.LoginAsync(request,IdentityService.NormalizeLogin(request),c,owner:true);
}).WithMetadata(loginBodyLimit).RequireRateLimiting("auth");
app.MapGet("/"+ownerPath+"/users",(HttpContext c)=>Users(c,true));
app.MapGet("/"+ownerPath+"/activity",(HttpContext c)=>Activity(c,true));
app.MapPost("/"+ownerPath+"/users/{id:guid}/role",(Guid id,RoleRequest input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Owner);if(input.Role is not(AccountRole.Employee or AccountRole.Administrator))throw new ApiException(400,"الدور غير صالح.");using var db=database.Connect();using var tx=db.BeginTransaction();using(var cmd=Database.Cmd(db,"UPDATE rr.users SET role=@r WHERE id=@id AND role<>2",("r",(int)input.Role),("id",id)))if(cmd.ExecuteNonQuery()!=1)throw new ApiException(404,"الحساب غير موجود.");using(var revoke=Database.Cmd(db,"DELETE FROM rr.sessions WHERE user_id=@id",("id",id)))revoke.ExecuteNonQuery();Database.Audit(db,p.Id,"role_changed",id);tx.Commit();return Results.NoContent();
});
app.MapPost("/"+ownerPath+"/users/{id:guid}/reset",(Guid id,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Owner);var temporary=Secrets.Token()[..24];using var db=database.Connect();using var tx=db.BeginTransaction();using(var cmd=Database.Cmd(db,"UPDATE rr.users SET password=@p,rotate=true WHERE id=@id AND role<>2",("p",Secrets.Password(temporary)),("id",id)))if(cmd.ExecuteNonQuery()!=1)throw new ApiException(404,"الحساب غير موجود.");using(var revoke=Database.Cmd(db,"DELETE FROM rr.sessions WHERE user_id=@id",("id",id)))revoke.ExecuteNonQuery();Database.Audit(db,p.Id,"temporary_password_issued",id);tx.Commit();return Results.Ok(new{temporaryPassword=temporary});
});
app.MapGet("/"+ownerPath+"/diagnostics",(HttpContext c)=>{identity.Require(c,AccountRole.Owner);using var db=database.Connect();return new{database="ready",utc=DateTimeOffset.UtcNow,version=typeof(Database).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,whatsappConfigured=!string.IsNullOrWhiteSpace(configuration["RR_WHATSAPP_TOKEN"]),storageAvailable=cloudFiles||Directory.Exists(fileRoot),storage=cloudFiles?"postgres":"local"};});
app.MapPost("/"+ownerPath+"/users/{id:guid}/name",(Guid id,NameRequest input,HttpContext c)=>
{
 var p=identity.Require(c,AccountRole.Owner);using var db=database.Connect();using var cmd=Database.Cmd(db,"UPDATE rr.users SET name=@n WHERE id=@id AND role<>2",("n",Secrets.Field(input.Name)),("id",id));if(cmd.ExecuteNonQuery()!=1)throw new ApiException(404,"الحساب غير موجود.");Database.Audit(db,p.Id,"user_name_changed",id);return Results.NoContent();
});
TemplateEndpoints.Map(app,database,identity);
InvitationEndpoints.Map(app,database,identity,crypto);
PersonalEndpoints.Map(app,database,identity);
HistoryEndpoints.Map(app,database,identity);
DocumentChangesEndpoints.Map(app,database,identity);
SupportEndpoints.Map(app,"/"+ownerPath,database,identity,supportJournal);
app.Run();

object Users(HttpContext c,bool owner)
{
 identity.Require(c,owner?AccountRole.Owner:AccountRole.Administrator);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT u.id,u.name,u.phone,u.email,u.job,u.department,u.role,u.approval,u.disabled,u.admin_note,(SELECT max(verified) FROM rr.leases l WHERE l.user_id=u.id),(SELECT action FROM rr.activity a WHERE a.actor=u.id ORDER BY id DESC LIMIT 1),(SELECT max(at) FROM rr.activity a WHERE a.actor=u.id) FROM rr.users u WHERE u.role<>2 ORDER BY u.created DESC");using var r=cmd.ExecuteReader();var rows=new List<object>();while(r.Read())rows.Add(new{id=r.GetGuid(0),name=r.GetString(1),phone=r.GetString(2),email=r.GetString(3),job=r.GetString(4),department=r.GetString(5),role=r.GetInt32(6),approval=r.GetInt32(7),disabled=r.GetBoolean(8),note=owner?null:r.GetString(9),lastSeen=r.IsDBNull(10)?(DateTime?)null:r.GetDateTime(10),lastAction=r.IsDBNull(11)?null:r.GetString(11),lastActionAt=r.IsDBNull(12)?(DateTime?)null:r.GetDateTime(12)});return rows;
}
object Activity(HttpContext c,bool owner)
{
 identity.Require(c,owner?AccountRole.Owner:AccountRole.Administrator);
 var before=long.TryParse(c.Request.Query["before"],out var cursor)&&cursor>0?cursor:long.MaxValue;
 var actor=Guid.TryParse(c.Request.Query["actor"],out var selected)?selected:Guid.Empty;
 var limit=int.TryParse(c.Request.Query["limit"],out var requested)?Math.Clamp(requested,1,500):100;
 using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT a.id,a.actor,u.name,a.action,a.target,a.at FROM rr.activity a JOIN rr.users u ON u.id=a.actor WHERE (@owner OR u.role=0) AND a.id<@before AND (@all OR a.actor=@actor) ORDER BY a.id DESC LIMIT @limit",("owner",owner),("before",before),("all",actor==Guid.Empty),("actor",actor),("limit",limit));
 using var r=cmd.ExecuteReader();var rows=new List<object>();while(r.Read())rows.Add(new{id=r.GetInt64(0),actor=r.GetGuid(1),name=r.GetString(2),action=r.GetString(3),target=r.IsDBNull(4)?(Guid?)null:r.GetGuid(4),at=r.GetDateTime(5)});return rows;
}
void CheckDocumentFormat(HttpContext context,NpgsqlConnection db,Guid user,Guid? document=null)
{
 var supported=int.TryParse(context.Request.Headers["X-Archive-Schema"],out var value)?value:1;
 using var query=Database.Cmd(db,"SELECT count(*) FROM rr.document_formats WHERE user_id=@u AND version>@v AND (@all OR id=@id)",("u",user),("v",supported),("all",document==null),("id",document??Guid.Empty));
 if(Convert.ToInt64(query.ExecuteScalar())>0)throw new ApiException(426,"حدّث التطبيق لعرض المستندات ذات التنسيق الجديد دون فقد عناصرها.");
}
void CheckChatPair(Principal p,Guid other)
{
 using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT role FROM rr.users WHERE id=@id AND approval=1",("id",other));var role=cmd.ExecuteScalar();
 if(role==null||!((p.Role==AccountRole.Employee&&(int)role==1)||(p.Role==AccountRole.Administrator&&(int)role==0)))throw new ApiException(403,"الدردشة محصورة بين الموظف والأدمن المعني.");
}
record UserDecision(bool Accept,string Note);
record EnabledRequest(bool Enabled);
record SettingRequest(string Value);
record OwnerLogin(string Password,Guid DeviceId);
record RoleRequest(AccountRole Role);
record ProfileChange(string Email,string Password,string? PhoneTicket);
record NameRequest(string Name);
