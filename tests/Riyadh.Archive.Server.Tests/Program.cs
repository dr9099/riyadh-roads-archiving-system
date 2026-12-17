using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

var root=Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,"../../../../../"));
if(args.SequenceEqual(new[]{"--database-config"})){DatabaseConfigurationChecks.Run();return;}
if(args.SequenceEqual(new[]{"--offline-recovery"})){await OfflineRecoveryChecks.Run(root);return;}
var master=Environment.GetEnvironmentVariable("RR_TEST_POSTGRES")??"Host=127.0.0.1;Port=15432;Username=rrtest;Database=postgres;Timeout=5";
var dbName="rr_integration_"+Guid.NewGuid().ToString("N");
using(var adminDb=new NpgsqlConnection(master)){adminDb.Open();using var c=new NpgsqlCommand("CREATE DATABASE "+dbName,adminDb);c.ExecuteNonQuery();}
var cs=new NpgsqlConnectionStringBuilder(master){Database=dbName}.ToString();using var ec=ECDsa.Create(ECCurve.NamedCurves.nistP256);
var secrets=new Dictionary<string,string?>{{"RR_DATABASE",cs},{"RR_MASTER_KEY",Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))},{"RR_LEASE_PRIVATE_KEY",Convert.ToBase64String(ec.ExportPkcs8PrivateKey())},{"RR_OWNER_PATH",Secrets.Token()[..32]},{"RR_OWNER_PASSWORD",Secrets.Token()},{"RR_FILE_ROOT",Path.Combine(root,".artifacts",dbName)},{"ASPNETCORE_ENVIRONMENT","Development"},{"ASPNETCORE_URLS","http://127.0.0.1:5189"}};
var config=new ConfigurationBuilder().AddInMemoryCollection(secrets).Build();var database=new Database(config);database.Migrate();var crypto=new ServerCrypto(config);
Guid employee=Guid.NewGuid(),other=Guid.NewGuid(),admin=Guid.NewGuid();const string password="test-password-strong-123";
using(var db=database.Connect())foreach(var u in new[]{(employee,"+966500000001",AccountRole.Employee),(other,"+966500000002",AccountRole.Employee),(admin,"+966500000003",AccountRole.Administrator)})IdentityService.Insert(db,u.Item1,u.Item2,u.Item1+"@example.invalid","اختبار "+u.Item3,"وظيفة","إدارة",Secrets.Password(password),u.Item3,1,false,crypto);
var dotnet=Path.Combine(root,".tools/dotnet/dotnet.exe");
var published=Environment.GetEnvironmentVariable("RR_TEST_SERVER_PACKAGE");
var info=new ProcessStartInfo(dotnet){WorkingDirectory=published is null?Path.Combine(root,"src/Riyadh.Archive.Server"):Path.GetFullPath(published),UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
#if DEBUG
const string buildConfiguration="Debug";
#else
const string buildConfiguration="Release";
#endif
info.ArgumentList.Add(published is null?Path.Combine(root,$"src/Riyadh.Archive.Server/bin/{buildConfiguration}/net10.0/Riyadh.Archive.Server.dll"):Path.Combine(info.WorkingDirectory,"Riyadh.Archive.Server.dll"));
foreach(var pair in secrets)info.Environment[pair.Key]=pair.Value;
// Restricted Windows test accounts cannot write to the system Event Log.
info.Environment["Logging__EventLog__LogLevel__Default"]="None";
using var process=Process.Start(info)!;var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();
var http=new HttpClient(new HttpClientHandler{UseCookies=false}){BaseAddress=new Uri("http://127.0.0.1:5189"),Timeout=TimeSpan.FromSeconds(15)};int passed=0;
void Check(bool value,string label){if(!value)throw new Exception("FAIL "+label);Console.WriteLine("PASS "+label);passed++;}
async Task<HttpResponseMessage> Request(HttpMethod method,string path,object? body=null,string? token=null){using var req=new HttpRequestMessage(method,path);if(body!=null)req.Content=JsonContent.Create(body);if(token!=null)req.Headers.Authorization=new("Bearer",token);return await http.SendAsync(req);}
async Task<AuthResponse> Login(string phone,Guid device){using var r=await Request(HttpMethod.Post,"api/auth/login",new LoginRequest(phone,password,device));r.EnsureSuccessStatusCode();return (await r.Content.ReadFromJsonAsync<AuthResponse>())!;}
try
{
    for(int i=0;;i++){try{using var ready=await http.GetAsync("health/ready");if(ready.IsSuccessStatusCode)break;}catch(HttpRequestException){}if(i>40||process.HasExited)throw new Exception("Server failed to start: "+(process.HasExited?await errors:"timeout"));await Task.Delay(250);}
    var device=Guid.NewGuid();var emp=await Login("+966500000001",device);var manager=await Login("+966500000003",Guid.NewGuid());var emp2=await Login("+966500000002",Guid.NewGuid());
    Check(emp.VaultKey!=null&&manager.VaultKey==null&&manager.SignedLease==null,"administrator never receives employee decryption key or write lease");
    await TemplateApiChecks.Run(http,emp,manager,Check);
    var parts=emp.SignedLease!.Split('.');Check(ec.VerifyData(Convert.FromBase64String(parts[0]),Convert.FromBase64String(parts[1]),HashAlgorithmName.SHA256),"server signs offline lease with pinned public key");
    using(var transfer=await Request(HttpMethod.Post,"api/auth/login",new LoginRequest("+966500000001",password,Guid.NewGuid())))Check(transfer.StatusCode==HttpStatusCode.Conflict,"second device cannot obtain concurrent write lease");
    using(var denied=await Request(HttpMethod.Get,"api/admin/users",token:emp.Token))Check(denied.StatusCode==HttpStatusCode.Forbidden,"employee cannot enumerate company accounts");
    var personalPut=new PersonalPut(Guid.NewGuid(),"notes",0,1,Convert.ToBase64String(RandomNumberGenerator.GetBytes(64)));
    using(var saved=await Request(HttpMethod.Put,"api/personal",personalPut,emp.Token))Check(saved.IsSuccessStatusCode,"private notes synchronize for the authenticated employee");
    using(var retry=await Request(HttpMethod.Put,"api/personal",personalPut,emp.Token))Check((await retry.Content.ReadFromJsonAsync<PersonalResult>())?.ServerRevision==1,"private note synchronization retries are idempotent");
    using(var privateData=await Request(HttpMethod.Get,"api/personal",token:emp2.Token))Check((await privateData.Content.ReadFromJsonAsync<List<RemotePersonal>>())!.Count==0,"private notes are isolated between employees");
    using(var denied=await Request(HttpMethod.Get,"api/personal",token:manager.Token))Check(denied.StatusCode==HttpStatusCode.Forbidden,"administrator cannot fetch personal notes or preferences");
    var road=new CatalogItem(Guid.NewGuid(),"network","الطرق",true,false);
    var power=new CatalogItem(Guid.NewGuid(),"network","الكهرباء",true,false);
    foreach(var network in new[]{road,power}){using var saved=await Request(HttpMethod.Put,"api/admin/catalog/"+network.Id,network,manager.Token);saved.EnsureSuccessStatusCode();}
    var supplier=new CatalogItem(Guid.NewGuid(),"supplier","مورد متعدد الشبكات",true,false,[road.Id,power.Id]);
    using(var saved=await Request(HttpMethod.Put,"api/admin/catalog/"+supplier.Id,supplier,manager.Token))Check(saved.IsSuccessStatusCode,"administrator assigns one supplier to multiple networks");
    using(var listed=await Request(HttpMethod.Get,"api/catalog",token:emp.Token)){var rows=(await listed.Content.ReadFromJsonAsync<List<CatalogItem>>())!;Check(rows.Single(x=>x.Id==supplier.Id).NetworkIds!.ToHashSet().SetEquals([road.Id,power.Id]),"employee catalog preserves all supplier network assignments");}
    using(var denied=await Request(HttpMethod.Put,"api/admin/catalog/"+supplier.Id,supplier,emp.Token))Check(denied.StatusCode==HttpStatusCode.Forbidden,"employees cannot change supplier networks");
    using(var invalid=await Request(HttpMethod.Put,"api/admin/catalog/"+supplier.Id,supplier with{NetworkIds=[supplier.Id]},manager.Token))Check(invalid.StatusCode==HttpStatusCode.BadRequest,"supplier cannot use a non-network catalog record as a network");
    using(var missing=await Request(HttpMethod.Put,"api/admin/catalog/"+supplier.Id,supplier with{NetworkIds=[]},manager.Token))Check(missing.StatusCode==HttpStatusCode.BadRequest,"supplier requires at least one explicit network");
    using(var deletion=await Request(HttpMethod.Delete,"api/admin/catalog/"+road.Id,token:manager.Token))Check(deletion.StatusCode==HttpStatusCode.Conflict,"network linked to a supplier cannot be deleted");
    using(var change=await Request(HttpMethod.Put,"api/admin/catalog/"+road.Id,road with{Kind="item"},manager.Token))Check(change.StatusCode==HttpStatusCode.Conflict,"linked network cannot change catalog kind");
    var doc=Guid.NewGuid();var meta=new DocumentMetadata(doc,employee,DocumentKind.Supplies,"عنوان","12","مشروع","شبكة","مورد",DocumentState.Draft,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow,1,30,4);
    var put=new SyncPut(Guid.NewGuid(),doc,0,1,Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)),meta,[supplier.Id,road.Id]);
    using(var first=await Request(HttpMethod.Put,"api/sync/document",put,emp.Token)){Check(first.IsSuccessStatusCode,"document upload accepted for its owner");var result=await first.Content.ReadFromJsonAsync<SyncResult>();Check(result?.ServerRevision==1,"server revision begins at one");}
    using(var retry=await Request(HttpMethod.Put,"api/sync/document",put,emp.Token)){var result=await retry.Content.ReadFromJsonAsync<SyncResult>();Check(result?.ServerRevision==1,"retry idempotency after uncertain network outcome");}
    using(var altered=await Request(HttpMethod.Put,"api/sync/document",put with{EncryptedPayload="changed"},emp.Token))Check(altered.StatusCode==HttpStatusCode.Conflict,"same operation identifier cannot rewrite content");
    using(var spoof=await Request(HttpMethod.Put,"api/sync/document",put,emp2.Token))Check(spoof.StatusCode==HttpStatusCode.BadRequest,"forged owner metadata is rejected");
    using(var forbidden=await Request(HttpMethod.Get,"api/sync/documents/"+doc,token:manager.Token))Check(forbidden.StatusCode==HttpStatusCode.Forbidden,"admin cannot fetch encrypted document payload");
    using(var hidden=await Request(HttpMethod.Get,"api/sync/documents/"+doc,token:emp2.Token))Check(hidden.StatusCode==HttpStatusCode.NotFound,"other employee cannot see document by identifier");
    using(var metadata=await Request(HttpMethod.Get,"api/admin/documents",token:manager.Token)){var body=await metadata.Content.ReadAsStringAsync();Check(metadata.IsSuccessStatusCode&&!body.Contains(put.EncryptedPayload)&&!body.Contains("vaultKey"),"admin endpoint returns only metadata");}
    using(var rename=await Request(HttpMethod.Put,"api/admin/catalog/"+supplier.Id,supplier with{Name="اسم آخر"},manager.Token))Check(rename.StatusCode==HttpStatusCode.Conflict,"supplier referenced by an archive cannot be renamed");
    using(var disable=await Request(HttpMethod.Put,"api/admin/catalog/"+supplier.Id,supplier with{Active=false},manager.Token))Check(disable.IsSuccessStatusCode,"used supplier can be retired without changing old documents");
    var race=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Request(HttpMethod.Put,"api/sync/document",put with{OperationId=Guid.NewGuid(),ExpectedServerRevision=1,LocalRevision=2},emp.Token)));Check(race.Count(x=>x.IsSuccessStatusCode)==1&&race.Count(x=>x.StatusCode==HttpStatusCode.Conflict)==1,"concurrent updates cannot overwrite each other");foreach(var r in race)r.Dispose();
    long changeCursor;
    using(var changes=await Request(HttpMethod.Get,"api/sync/changes?after=0",token:emp.Token))
    {
        var page=(await changes.Content.ReadFromJsonAsync<DocumentChangesPage>())!;changeCursor=page.NextCursor;
        Check(page.Changes.Count==1&&page.Changes[0].Document.ServerRevision==2&&!page.HasMore,"incremental feed returns latest document revision once");
    }
    using(var unchanged=await Request(HttpMethod.Get,"api/sync/changes?after="+changeCursor,token:emp.Token)){var page=(await unchanged.Content.ReadFromJsonAsync<DocumentChangesPage>())!;Check(page.Changes.Count==0&&page.NextCursor==changeCursor,"unchanged archive sends no document payloads");}
    using(var isolated=await Request(HttpMethod.Get,"api/sync/changes?after=0",token:emp2.Token))Check((await isolated.Content.ReadFromJsonAsync<DocumentChangesPage>())!.Changes.Count==0,"incremental cursor is scoped to the employee");
    using(var denied=await Request(HttpMethod.Get,"api/sync/changes?after=0",token:manager.Token))Check(denied.StatusCode==HttpStatusCode.Forbidden,"administrator cannot access incremental document contents");
    using(var invalid=await Request(HttpMethod.Get,"api/sync/changes?after=-1",token:emp.Token))Check(invalid.StatusCode==HttpStatusCode.BadRequest,"negative incremental cursor is rejected");
    using(var ahead=await Request(HttpMethod.Get,"api/sync/changes?after=9223372036854775807",token:emp.Token))Check(ahead.StatusCode==HttpStatusCode.Conflict,"restored older server cannot silently accept a future client cursor");
    using(var legacy=database.Connect())using(var insert=Database.Cmd(legacy,"INSERT INTO rr.documents VALUES(@u,@id,1,@p,@m,now())",("u",employee),("id",Guid.NewGuid()),("p","legacy-write"),("m",JsonSerializer.Serialize(meta))))insert.ExecuteNonQuery();
    using(var legacy=await Request(HttpMethod.Get,"api/sync/changes?after="+changeCursor,token:emp.Token)){var page=(await legacy.Content.ReadFromJsonAsync<DocumentChangesPage>())!;Check(page.Changes.Single().Document.EncryptedPayload=="legacy-write","database trigger captures writes without a client-supplied cursor");changeCursor=page.NextCursor;}
    using(var seed=database.Connect())using(var tx=seed.BeginTransaction())
    {
        for(int i=0;i<3;i++){using var insert=Database.Cmd(seed,"INSERT INTO rr.documents VALUES(@u,@id,1,@p,@m,now())",("u",employee),("id",Guid.NewGuid()),("p",new string('A',3*1024*1024)),("m",JsonSerializer.Serialize(meta)));insert.ExecuteNonQuery();}tx.Commit();
    }
    using(var bounded=await Request(HttpMethod.Get,"api/sync/changes?after="+changeCursor,token:emp.Token)){var page=(await bounded.Content.ReadFromJsonAsync<DocumentChangesPage>())!;Check(page.Changes.Count==2&&page.HasMore,"incremental response bounds large payload pages");changeCursor=page.NextCursor;}
    using(var remaining=await Request(HttpMethod.Get,"api/sync/changes?after="+changeCursor,token:emp.Token)){var page=(await remaining.Content.ReadFromJsonAsync<DocumentChangesPage>())!;Check(page.Changes.Count==1&&!page.HasMore,"continuation retrieves remaining documents without skipping");changeCursor=page.NextCursor;}
    using(var firstWriter=database.Connect())using(var tx=firstWriter.BeginTransaction())using(var secondWriter=database.Connect())
    {
        using(var insert=Database.Cmd(firstWriter,"INSERT INTO rr.documents VALUES(@u,@id,1,@p,@m,now())",("u",employee),("id",Guid.NewGuid()),("p","first-uncommitted"),("m",JsonSerializer.Serialize(meta))))insert.ExecuteNonQuery();
        using var second=Database.Cmd(secondWriter,"INSERT INTO rr.documents VALUES(@u,@id,1,@p,@m,now())",("u",employee),("id",Guid.NewGuid()),("p","second-writer"),("m",JsonSerializer.Serialize(meta)));var waiting=second.ExecuteNonQueryAsync();
        using(var inProgress=await Request(HttpMethod.Get,"api/sync/changes?after="+changeCursor,token:emp.Token))Check((await inProgress.Content.ReadFromJsonAsync<DocumentChangesPage>())!.Changes.Count==0,"uncommitted earlier change prevents later cursor publication");
        tx.Commit();await waiting;
    }
    using(var committed=await Request(HttpMethod.Get,"api/sync/changes?after="+changeCursor,token:emp.Token)){var page=(await committed.Content.ReadFromJsonAsync<DocumentChangesPage>())!;Check(page.Changes.Count==2&&page.Changes[0].Document.EncryptedPayload=="first-uncommitted"&&page.Changes[1].Document.EncryptedPayload=="second-writer","concurrent commits cannot hide a lower sequence behind the cursor");}
    // Exercise upgrade with existing rows inside this randomly named disposable test database only.
    using(var oldSchema=database.Connect())using(var reset=Database.Cmd(oldSchema,"DROP TRIGGER document_change ON rr.documents; DROP TABLE rr.document_changes; DROP TABLE rr.document_change_clock; DROP TABLE rr.login_admission; DROP TABLE rr.account_invites; DROP TABLE rr.cloud_files; DROP TABLE rr.file_upload_chunks; DROP TABLE rr.file_uploads; DELETE FROM rr.schema_versions WHERE version>=2;"))reset.ExecuteNonQuery();
    database.Migrate();
    using(var upgraded=await Request(HttpMethod.Get,"api/sync/changes?after=0",token:emp.Token)){var page=(await upgraded.Content.ReadFromJsonAsync<DocumentChangesPage>())!;Check(page.Changes.Count>0&&page.Changes.All(x=>x.Sequence>0),"schema upgrade backfills existing documents into incremental feed");}
    long migratedClock;using(var migrated=database.Connect())using(var query=Database.Cmd(migrated,"SELECT value FROM rr.document_change_clock WHERE user_id=@u",("u",employee)))migratedClock=(long)query.ExecuteScalar()!;
    database.Migrate();using(var unchanged=database.Connect())using(var query=Database.Cmd(unchanged,"SELECT value FROM rr.document_change_clock WHERE user_id=@u",("u",employee)))Check((long)query.ExecuteScalar()! == migratedClock,"repeated migration preserves existing change cursors");
    await InvitationChecks.Run(http,database,manager,emp,Check);
    await CloudFileChecks.Run(info,database,crypto,emp,emp2,root,Check);
    var historyEntry=new HistoryEnvelope(Guid.NewGuid(),doc,"encrypted-audit","encrypted-previous");
    using(var saved=await Request(HttpMethod.Put,"api/history",new[]{historyEntry},emp.Token))Check(saved.IsSuccessStatusCode,"private document history can synchronize");
    using(var retry=await Request(HttpMethod.Put,"api/history",new[]{historyEntry},emp.Token))Check(retry.IsSuccessStatusCode,"history retries are idempotent");
    using(var rewrite=await Request(HttpMethod.Put,"api/history",new[]{historyEntry with{PreviousPayload="rewritten"}},emp.Token))Check(rewrite.StatusCode==HttpStatusCode.Conflict,"prior document history is immutable on server");
    using(var read=await Request(HttpMethod.Get,"api/history?after=0",token:emp.Token))Check((await read.Content.ReadFromJsonAsync<List<RemoteHistory>>())!.Single().Entry==historyEntry,"history cursor returns the original encrypted previous values");
    using(var isolated=await Request(HttpMethod.Get,"api/history?after=0",token:emp2.Token))Check((await isolated.Content.ReadFromJsonAsync<List<RemoteHistory>>())!.Count==0,"history is isolated between employees");
    using(var denied=await Request(HttpMethod.Get,"api/history",token:manager.Token))Check(denied.StatusCode==HttpStatusCode.Forbidden,"administrator cannot read private previous values");
    var formatted=put with{OperationId=Guid.NewGuid(),ExpectedServerRevision=2,LocalRevision=3,SchemaVersion=2,ClientSchemaVersion=2};
    using(var updated=await Request(HttpMethod.Put,"api/sync/document",formatted,emp.Token))Check(updated.IsSuccessStatusCode,"new document format is recorded atomically with customized document");
    using(var legacy=await Request(HttpMethod.Put,"api/sync/document",put with{OperationId=Guid.NewGuid(),ExpectedServerRevision=3,LocalRevision=4},emp.Token))Check((int)legacy.StatusCode==426,"older client cannot overwrite and discard document customization");
    using(var legacyRead=await Request(HttpMethod.Get,"api/sync/documents/"+doc,token:emp.Token))Check((int)legacyRead.StatusCode==426,"older client is asked to update before viewing customized document");
    using(var modern=new HttpRequestMessage(HttpMethod.Get,"api/sync/documents/"+doc))
    {
        modern.Headers.Authorization=new("Bearer",emp.Token);modern.Headers.Add("X-Archive-Schema","2");using var response=await http.SendAsync(modern);
        Check(response.IsSuccessStatusCode&&(await response.Content.ReadFromJsonAsync<RemoteDocument>())!.ServerRevision==3,"compatible client reads preserved customized document after legacy edit rejection");
    }
    using(var restored=await Request(HttpMethod.Put,"api/sync/document",put with{OperationId=Guid.NewGuid(),ExpectedServerRevision=3,LocalRevision=4,ClientSchemaVersion=2},emp.Token))Check(restored.IsSuccessStatusCode,"compatible client can intentionally restore older document format without a false update block");
    long beforeTemplate;using(var db=database.Connect())using(var clock=Database.Cmd(db,"SELECT value FROM rr.document_change_clock WHERE user_id=@u",("u",employee)))beforeTemplate=(long)clock.ExecuteScalar()!;
    using(var updated=await Request(HttpMethod.Put,"api/sync/document",put with{OperationId=Guid.NewGuid(),ExpectedServerRevision=4,LocalRevision=5,SchemaVersion=3,ClientSchemaVersion=3},emp.Token))Check(updated.IsSuccessStatusCode,"template-bearing document declares format three without losing prior versions");
    using(var oldFeed=await Request(HttpMethod.Get,"api/sync/changes?after="+beforeTemplate,token:emp.Token))Check((int)oldFeed.StatusCode==426,"older incremental client must update before receiving template snapshots");
    using(var legacy=await Request(HttpMethod.Put,"api/sync/document",put with{OperationId=Guid.NewGuid(),ExpectedServerRevision=5,LocalRevision=6,SchemaVersion=2,ClientSchemaVersion=2},emp.Token))Check((int)legacy.StatusCode==426,"format-two client cannot erase a format-three template snapshot");
    using(var modern=new HttpRequestMessage(HttpMethod.Get,"api/sync/changes?after="+beforeTemplate)){modern.Headers.Authorization=new("Bearer",emp.Token);modern.Headers.Add("X-Archive-Schema","3");using var response=await http.SendAsync(modern);Check(response.IsSuccessStatusCode,"current incremental client can receive format-three documents");}
    var file=Guid.NewGuid();var bytes="confidential test attachment"u8.ToArray();using(var request=new HttpRequestMessage(HttpMethod.Put,"api/files/"+file){Content=new ByteArrayContent(bytes)}){request.Headers.Authorization=new("Bearer",emp.Token);request.Headers.Add("X-Content-SHA256",Convert.ToHexString(SHA256.HashData(bytes)));using var response=await http.SendAsync(request);Check(response.IsSuccessStatusCode,"file upload verifies digest");}
    using(var forbidden=await Request(HttpMethod.Get,"api/files/"+file,token:manager.Token))Check(forbidden.StatusCode==HttpStatusCode.NotFound,"admin cannot download employee archive attachment");
    using(var download=await Request(HttpMethod.Get,"api/files/"+file,token:emp.Token))Check((await download.Content.ReadAsByteArrayAsync()).SequenceEqual(bytes),"chunk-encrypted server file round trip");
    if(args.Contains("--rollout"))
        await ReplicaChecks.Run(info,database,crypto,http,emp,manager,put,doc,device,file,bytes,password,root,Check);
    Check(!System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(secrets["RR_FILE_ROOT"]!,employee.ToString("N"),file.ToString("N")))).Contains("confidential"),"server files are encrypted at rest, including chat uploads");
    using(var privateChat=await Request(HttpMethod.Post,"api/chat",new SendChat(other,"forbidden",null,null),emp.Token))Check(privateChat.StatusCode==HttpStatusCode.Forbidden,"employee-to-employee chat forbidden");
    using(var sent=await Request(HttpMethod.Post,"api/chat",new SendChat(admin,"ملاحظة خاصة",null,null),emp.Token))Check(sent.IsSuccessStatusCode,"employee and administrator can chat");
    using(var third=await Request(HttpMethod.Get,"api/chat/"+employee,token:emp2.Token))Check(third.StatusCode==HttpStatusCode.Forbidden,"third party cannot read conversation");
    using(var otp=await Request(HttpMethod.Post,"api/auth/otp",new OtpRequest("+966500000005","register")))Check(otp.StatusCode==HttpStatusCode.ServiceUnavailable,"OTP fails closed when provider is unconfigured");
    using var ownerRequest=new HttpRequestMessage(HttpMethod.Post,secrets["RR_OWNER_PATH"]+"/login"){Content=JsonContent.Create(new{password=secrets["RR_OWNER_PASSWORD"],deviceId=Guid.NewGuid()})};ownerRequest.Headers.Add("X-Portal","1");using var ownerResponse=await http.SendAsync(ownerRequest);ownerResponse.EnsureSuccessStatusCode();var owner=(await ownerResponse.Content.ReadFromJsonAsync<AuthResponse>())!;
    using(var forbidden=await Request(HttpMethod.Get,"api/sync/documents",token:owner.Token))Check(forbidden.StatusCode==HttpStatusCode.Forbidden,"owner is denied document payloads");
    using(var denied=await Request(HttpMethod.Get,"api/history",token:owner.Token))Check(denied.StatusCode==HttpStatusCode.Forbidden,"owner cannot read private previous values");
    await SupportChecks.Run(http,database,secrets["RR_OWNER_PATH"]!,owner,emp2,manager,ownerResponse.Headers.GetValues("Set-Cookie").First().Split(';')[0],Check);
    using(var firstPage=await Request(HttpMethod.Get,"api/admin/activity?limit=2&actor="+employee,token:manager.Token))
    {
        var page=JsonDocument.Parse(await firstPage.Content.ReadAsStringAsync()).RootElement;
        Check(page.GetArrayLength()==2&&page.EnumerateArray().All(x=>x.GetProperty("actor").GetGuid()==employee),"activity filters by employee within administrator permissions");
        var lastId=page[1].GetProperty("id").GetInt64();
        using var nextPage=await Request(HttpMethod.Get,"api/admin/activity?limit=2&before="+lastId+"&actor="+employee,token:manager.Token);
        var older=JsonDocument.Parse(await nextPage.Content.ReadAsStringAsync()).RootElement;
        Check(older.GetArrayLength()>0&&older.EnumerateArray().All(x=>x.GetProperty("id").GetInt64()<lastId),"activity cursor reaches older records without duplicate page entries");
    }
    using(var denied=await Request(HttpMethod.Get,"api/admin/activity?actor="+admin,token:manager.Token))Check(JsonDocument.Parse(await denied.Content.ReadAsStringAsync()).RootElement.GetArrayLength()==0,"activity filter cannot reveal administrator records to company admin");
    using(var rename=await Request(HttpMethod.Post,secrets["RR_OWNER_PATH"]+"/users/"+employee+"/name",new{name="اسم مصحح"},owner.Token))Check(rename.IsSuccessStatusCode,"owner can correct employee name through protected endpoint");
    using(var reset=await Request(HttpMethod.Post,secrets["RR_OWNER_PATH"]+"/users/"+other+"/reset",new{},owner.Token)){reset.EnsureSuccessStatusCode();var temp=JsonDocument.Parse(await reset.Content.ReadAsStringAsync()).RootElement.GetProperty("temporaryPassword").GetString();using var login=await Request(HttpMethod.Post,"api/auth/login",new LoginRequest("+966500000002",temp!,emp2.User.Id));var rotated=(await login.Content.ReadFromJsonAsync<AuthResponse>())!;Check(rotated.User.MustChangePassword&&rotated.VaultKey==null,"temporary reset cannot reveal vault before password change");using var blocked=await Request(HttpMethod.Get,"api/catalog",token:rotated.Token);Check(blocked.StatusCode==HttpStatusCode.Forbidden,"forced password rotation blocks other operations");}
    var cookie=ownerResponse.Headers.GetValues("Set-Cookie").First().Split(';')[0];using(var req=new HttpRequestMessage(HttpMethod.Post,secrets["RR_OWNER_PATH"]+"/users/"+employee+"/role"){Content=JsonContent.Create(new{role=1})}){req.Headers.Add("Cookie",cookie);using var blocked=await http.SendAsync(req);Check(blocked.StatusCode==HttpStatusCode.Forbidden,"cookie mutations require CSRF token");}
    using(var stop=await Request(HttpMethod.Post,"api/admin/users/"+employee+"/enabled",new{enabled=false},manager.Token))stop.EnsureSuccessStatusCode();using(var revoked=await Request(HttpMethod.Post,"api/session/renew",new{},emp.Token))Check(revoked.StatusCode==HttpStatusCode.Unauthorized,"disabled user cannot renew cached session");
    foreach(var name in new[]{"owner.html","owner.html.gz","owner.html.br","portal.js","portal.js.gz","portal.js.br"})
    {
        using var response=await http.GetAsync(name);
        if(response.StatusCode!=HttpStatusCode.NotFound)throw new InvalidOperationException("A private portal asset was reachable at a public route.");
    }
    Check(true,"private portal has no downloadable public files or static compression variants");
    using(var portal=await http.GetAsync(secrets["RR_OWNER_PATH"]!))
        Check(portal.IsSuccessStatusCode&&portal.Headers.CacheControl?.NoStore==true&&(await portal.Content.ReadAsStringAsync()).Contains("?asset=portal"),"private portal HTML resolves its script relative to its protected route");
    using(var script=await http.GetAsync(secrets["RR_OWNER_PATH"]+"?asset=portal"))
        Check(script.IsSuccessStatusCode&&script.Headers.CacheControl?.NoStore==true&&script.Content.Headers.ContentType?.MediaType=="text/javascript","private script served through configured route with no-store");
    await RestoreDatabaseChecks.Run(master,secrets,root,Check);
    if(args.Contains("--load"))await LoadChecks.Run(database,crypto,http,process,root,Check);
    using(var largeLogin=await Request(HttpMethod.Post,"api/auth/login",new LoginRequest(new string('x',8192),password,Guid.NewGuid())))
        Check(largeLogin.StatusCode==HttpStatusCode.RequestEntityTooLarge,"oversized login request is refused before credentials are processed");
    if(!process.HasExited){process.Kill(true);await process.WaitForExitAsync();}
    var runtimeLog=await output+await errors;
    Check(!runtimeLog.Contains(secrets["RR_OWNER_PATH"]!,StringComparison.Ordinal),"routine framework logs omit the private owner portal route");
    Console.WriteLine($"SUCCESS: {passed} PostgreSQL / HTTP integration checks.");
}
catch(Exception failure)
{
    Console.Error.WriteLine(failure.ToString());Environment.ExitCode=1;
    if(!process.HasExited){process.Kill(true);await process.WaitForExitAsync();}
    var failedLog=await output+await errors;
    File.WriteAllText(Path.Combine(root,".artifacts","integration-failure.log"),failedLog.Replace(secrets["RR_OWNER_PATH"]!,"[private-route]"));
    foreach(var match in System.Text.RegularExpressions.Regex.Matches(failedLog,"Request failed: [A-Za-z.]+; trace [a-fA-F0-9]{32}"))
        Console.Error.WriteLine(match);
}
finally
{
    if(!process.HasExited){process.Kill(true);await process.WaitForExitAsync();}http.Dispose();
    NpgsqlConnection.ClearAllPools();using var db=new NpgsqlConnection(master);db.Open();using var drop=new NpgsqlCommand("DROP DATABASE "+dbName+" WITH (FORCE)",db);drop.ExecuteNonQuery();
}
