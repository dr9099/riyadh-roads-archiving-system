using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;

var root=Path.Combine(Path.GetTempPath(),"RiyadhArchive-Tests-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
var clock=new TestClock(DateTimeOffset.Parse("2026-11-20T09:00:00Z"));
var user=Guid.NewGuid();var device=Guid.NewGuid();var key=RandomNumberGenerator.GetBytes(32);
var access=new AccessPolicy(new(user,device,AccountRole.Employee,clock.GetUtcNow(),clock.GetUtcNow().AddHours(3)),clock);
var db=Path.Combine(root,"test.db");int passed=0;
void Check(bool ok,string name){if(!ok)throw new Exception("FAIL: "+name);passed++;Console.WriteLine("PASS "+name);}
void Throws<T>(Action action,string name) where T:Exception {try{action();}catch(T){Check(true,name);return;}throw new Exception("FAIL (no exception): "+name);}
ArchiveDocument original;
TemplateChecks.Run(root,key,user,access,Check);
RestoreBoundsChecks.Run(root,key,user,access,Check);
var trace=Guid.NewGuid().ToString("N");
Check(new ServiceFailure("تعذر الحفظ",trace).UserMessage("fallback").EndsWith(trace),"service failure preserves support trace for desktop messages");
Check(new ServiceFailure("تعذر الحفظ","https://private.invalid/secret").UserMessage("fallback")=="تعذر الحفظ","invalid trace cannot expose a server address through diagnostics");
Check(new ServiceFailure(null,trace).UserMessage("fallback").StartsWith("fallback"),"missing service error retains fallback and support trace");
Check(new ServiceFailure(new string('x',2001)).UserMessage("fallback")=="fallback","oversized service error cannot flood the user interface");
using(var store=new ArchiveStore(db,key,access))
{
    original=new(){UserId=user,Kind=DocumentKind.Supplies,Title="وثيقة سرية اختبار",Calculation=CalculationMode.LocalArithmetic,Tax=TaxMode.Inclusive};
    original.Lines.Add(new(){Item="صمام 300 مم",Requested=146,Received=284,Amount=9808.04m});store.Save(original);
    Check(original.Revision==1&&store.PendingCount()==1,"atomic draft and durable outbox");
    var result=ArchiveRules.Calculate(original);Check(result.Remaining==-138&&result.Surplus==138&&result.Total==9808.04m,"surplus preserves negative remaining with decimal precision");
    original.Calculation=CalculationMode.Manual;original.ManualTotal=77;store.Save(original);Check(ArchiveRules.Calculate(original).Total==77&&ArchiveRules.Calculate(original).Remaining==null,"manual mode preserves entered results");
    store.WritePersonal("preferences",new UserPreferences(CalculationMode.LocalArithmetic));Check(store.Find(original.Id)!.Calculation==CalculationMode.Manual,"preference change does not recalculate existing documents");
    var created=original.CreatedUtc;original.CreatedUtc=created.AddYears(-10);store.Save(original);Check(original.CreatedUtc==created,"created timestamp cannot be rewritten");
    store.Save(original,true);var savedRevision=original.Revision;original.Title="تعديل نهائي";
    Throws<InvalidOperationException>(()=>store.Save(original),"final document edits require a reason");
    Check(store.Find(original.Id)!.Revision==savedRevision,"rejected edit leaves stored document intact");
    store.Save(original,reason:"تصحيح اسم");var history=store.History(original.Id).First();Check(store.PreviousRevision(history.Id)!.Title=="وثيقة سرية اختبار","audit retains encrypted previous content");
    var stale=store.Find(original.Id)!;original.Subject="تحديث";store.Save(original,reason:"تصحيح");Throws<InvalidOperationException>(()=>store.Save(stale,reason:"قديم"),"stale revision does not overwrite newer work");
    var fake=new ArchiveDocument{UserId=Guid.NewGuid(),Title="other"};Throws<UnauthorizedAccessException>(()=>store.Save(fake),"owner boundary rejects foreign documents");
    var pdf=Path.Combine(root,"original.pdf");File.WriteAllBytes(pdf,"%PDF-1.4\nexample"u8.ToArray());store.Import(original,pdf,"إرفاق");
    Check(store.ReadAttachment(original.Id,original.Attachments[0]).SequenceEqual(File.ReadAllBytes(pdf)),"encrypted attachment round trip");
    Throws<InvalidOperationException>(()=>store.Import(original,pdf,"تكرار"),"duplicate attachment prevented");
    var bad=Path.Combine(root,"bad.pdf");File.WriteAllText(bad,"<script>not pdf</script>");Throws<InvalidDataException>(()=>store.Import(original,bad,"ملف"),"extension spoofing rejected");
    var metadata=JsonSerializer.Serialize(MetadataProjection.From(original));Check(!metadata.Contains("صمام")&&!metadata.Contains("original.pdf")&&!metadata.Contains("Justification"),"administrator projection excludes content and attachments");
    var backup=store.Snapshot();var path=Path.Combine(root,"backup.rrbackup");BackupFile.Write(path,backup,"a long secret test phrase");
    Check(BackupFile.Read(path,"a long secret test phrase").Attachments.Count==1,"encrypted backup contains attachments");
    Throws<CryptographicException>(()=>BackupFile.Read(path,"wrong secret password"),"wrong backup password rejected");
    Check(store.RestoreNewOnly(backup)==0,"repeat restore does not duplicate documents");
    original.Subject="newer";store.Save(original,reason:"تصحيح");Check(store.PreviewRestore(backup).Single().Disposition.StartsWith("تعارض"),"restore exposes conflicts");
    Check(store.RestoreNewOnly(backup)==0&&store.Find(original.Id)!.Subject=="newer","restore never silently overwrites newer work");
    using var restored=new ArchiveStore(Path.Combine(root,"restored.db"),key,access);
    Check(restored.RestoreNewOnly(backup)==1&&restored.ReadAttachment(original.Id,original.Attachments[0]).Length>0,"restore into empty vault includes verified attachments");
    Check(restored.PendingCount()==1,"restored work enters synchronization outbox");
    var evil=backup with {UserId=Guid.NewGuid()};Throws<UnauthorizedAccessException>(()=>store.PreviewRestore(evil),"backup owner mismatch rejected");
    var streaming=Path.Combine(root,"streaming.rrbackup");BackupArchive.Write(streaming,store,"a long secret test phrase");
    using(var archive=new BackupArchive(streaming,"a long secret test phrase"))
    {
        Check(archive.Manifest.Attachments.Count==0&&archive.Attachment(original.Id,original.Attachments[0].Id).SequenceEqual(File.ReadAllBytes(pdf)),"streaming archive decrypts one attachment independently");
        using var target=new ArchiveStore(Path.Combine(root,"stream-restore.db"),key,access);
        Check(target.RestoreSelected(archive.Manifest,new HashSet<Guid>{original.Id},new HashSet<Guid>(),true,"اختبار",archive.Attachment,archive.History)==1,"streaming backup restores without materializing all attachments");
        Check(target.History(original.Id).Count==store.History(original.Id).Count+1,"backup restoration includes prior audit history plus restoration event");
        Check(archive.Manifest.HistoryIds!.All(id=>target.HistoryEnvelope(id)==store.HistoryEnvelope(id)),"backup keeps immutable history envelopes unchanged for synchronization");
    }
    Throws<CryptographicException>(()=>{using var invalid=new BackupArchive(streaming,"incorrect backup phrase");},"streaming archive wrong password rejected");
    store.WritePersonal("notes",new List<PersonalNote>{new(Guid.NewGuid(),"ملاحظة","نص",DateTimeOffset.UtcNow)});
    var restoreCount=store.RestoreSelected(backup,new HashSet<Guid>{original.Id},new HashSet<Guid>(),false,"اعتماد نسخة سابقة");
    Check(restoreCount==1&&store.Find(original.Id)!.Subject!="newer","explicit conflict choice restores selected historical contents");
    Check(store.PreviousRevision(store.History(original.Id).First().Id)!.Subject=="newer","conflict restore retains overwritten contents in history");
    original=store.Find(original.Id)!;original.Subject="newer";store.Save(original,reason:"إكمال الاختبار");
    var next=store.NextUpload()!;original.Subject="newer local while upload in flight";store.Save(original,reason:"تعديل أثناء الرفع");
    Check(store.NextUpload()!.Operation==next.Operation,"in-flight upload keeps operation and payload stable");
    store.Acknowledge(next.Operation,new(original.Id,1,next.Document.Revision));
    Check(store.PendingCount()==1&&store.NextUpload()!.Document.Subject=="newer local while upload in flight","acknowledging old upload preserves newer local edits");
    original.Subject="newer";store.Save(original,reason:"إكمال الاختبار");
}
using(var reopened=new ArchiveStore(db,key,access))Check(reopened.Find(original.Id)!.Subject=="newer","durable recovery after closing and reopening database");
using(var foreign=new ArchiveStore(db,key,new(new(Guid.NewGuid(),device,AccountRole.Employee,clock.GetUtcNow(),clock.GetUtcNow().AddHours(3)),clock)))Check(foreign.ListDocuments().Count==0&&foreign.Find(original.Id)==null,"query isolation within shared database");
using(var admin=new ArchiveStore(db,key,new(new(user,device,AccountRole.Administrator,clock.GetUtcNow(),clock.GetUtcNow().AddHours(3)),clock)))Throws<UnauthorizedAccessException>(()=>admin.Find(original.Id),"admin cannot open document payloads");
clock.Now=clock.Now.AddHours(3);
using(var expired=new ArchiveStore(db,key,access))
{Check(expired.Find(original.Id)!=null,"expired lease still permits viewing");Throws<UnauthorizedAccessException>(()=>expired.Save(original,reason:"تعديل"),"exact three-hour expiry blocks writes");Throws<UnauthorizedAccessException>(()=>expired.Snapshot(),"expired lease blocks backup export");}
var crypt=new Encryption(key);var cipher=crypt.Seal("secret"u8.ToArray(),"a");cipher[^1]^=1;Throws<CryptographicException>(()=>crypt.Open(cipher,"a"),"ciphertext tampering rejected");
Check(!Encoding.UTF8.GetString(File.ReadAllBytes(db)).Contains("وثيقة"),"document text not present as plaintext in SQLite file");
var rollbackClock=new TestClock(DateTimeOffset.UtcNow);var rollbackAccess=new AccessPolicy(new(user,device,AccountRole.Employee,rollbackClock.Now,rollbackClock.Now.AddHours(3)),rollbackClock);Check(rollbackAccess.CanWrite,"fresh lease permits writing");rollbackClock.Now=rollbackClock.Now.AddMinutes(-5);Check(!rollbackAccess.CanWrite,"clock rollback cannot extend offline write permission");
var privateAccess=new AccessPolicy(new(user,device,AccountRole.Employee,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddHours(3)));
using(var personal=new ArchiveStore(Path.Combine(root,"personal.db"),key,privateAccess))
{
    personal.WritePersonal("notes",new List<PersonalNote>{new(Guid.NewGuid(),"أولاً","خاص",DateTimeOffset.UtcNow)});var pending=personal.NextPersonalUpload()!;
    personal.WritePersonal("notes",new List<PersonalNote>{new(Guid.NewGuid(),"ثانياً","خاص",DateTimeOffset.UtcNow)});
    Check(personal.NextPersonalUpload()!.EncryptedPayload==pending.EncryptedPayload,"personal upload freezes encrypted payload during retries");
    personal.AcknowledgePersonal(pending.OperationId,new("notes",1,pending.LocalRevision));Check(personal.PersonalPending("notes"),"personal acknowledgment preserves newer unsent note");
    var latest=personal.NextPersonalUpload()!;var remote=new RemotePersonal("notes",2,latest.EncryptedPayload);
    Throws<InvalidOperationException>(()=>personal.ApplyPersonal(remote),"personal pull cannot overwrite pending local notes");
    personal.ApplyPersonal(remote,true,"اختيار صريح");Check(!personal.PersonalPending("notes")&&personal.ReadPersonal<List<PersonalNote>>("notes",[]).Single().Title=="ثانياً","explicit personal conflict choice updates contents and clears only chosen pending data");
    personal.WritePersonal("companySettings",new{value="cached"});Check(personal.NextPersonalUpload()==null,"company settings cache does not become private synchronization data");
}
using(var historySource=new ArchiveStore(Path.Combine(root,"history-source.db"),key,privateAccess))
using(var historyTarget=new ArchiveStore(Path.Combine(root,"history-target.db"),key,privateAccess))
{
    var document=new ArchiveDocument{UserId=user,Title="قبل التصحيح"};historySource.Save(document,true);document.Title="بعد التصحيح";historySource.Save(document,reason:"تصحيح الاسم");
    var pending=historySource.PendingHistory();Check(pending.Count==2,"history includes every local revision even when document uploads are compacted");
    Check(historySource.PendingHistory().SequenceEqual(pending),"history envelopes are immutable across retries");
    historySource.AcknowledgeHistory(pending);Check(historySource.PendingHistory().Count==0&&historySource.HistoryCursor()==0,"history upload acknowledgment does not skip older remote history");
    var remote=pending.Select((e,i)=>new RemoteHistory(i+1,e)).ToList();historyTarget.ApplyHistory(remote);
    Check(historyTarget.History(document.Id).Count==2&&historyTarget.PendingHistory().Count==0&&historyTarget.HistoryCursor()==2,"history synchronizes to another device without being requeued");
    var audit=historyTarget.History(document.Id).Single(x=>x.Reason=="تصحيح الاسم");Check(historyTarget.PreviousRevision(audit.Id)!.Title=="قبل التصحيح","synchronized history retains previous values and correction reason");
    using var foreign=new ArchiveStore(Path.Combine(root,"history-foreign.db"),key,new(new(Guid.NewGuid(),device,AccountRole.Employee,DateTimeOffset.UtcNow,DateTimeOffset.UtcNow.AddHours(3))));
    Throws<CryptographicException>(()=>foreign.ApplyHistory(remote),"history envelopes cannot be replayed into another account");
    Throws<InvalidDataException>(()=>historyTarget.ApplyHistory([new(3,pending[1] with{DocumentId=Guid.NewGuid()})]),"history rejects forged document identity");
    Check(historyTarget.HistoryCursor()==2,"invalid history batch does not advance download cursor");
}
var incrementalPath=Path.Combine(root,"incremental.db");
using(var source=new ArchiveStore(Path.Combine(root,"incremental-source.db"),key,privateAccess))
using(var target=new ArchiveStore(incrementalPath,key,privateAccess))
{
    var document=new ArchiveDocument{UserId=user,Title="مزامنة تدريجية"};source.Save(document);
    var path=Path.Combine(root,"incremental.pdf");File.WriteAllBytes(path,"%PDF-1.4 synthetic incremental attachment"u8.ToArray());var file=source.Import(document,path);
    var pending=source.NextUpload()!;var change=new DocumentChange(1,new(document.Id,1,pending.EncryptedPayload,DateTimeOffset.UtcNow));
    Throws<FileNotFoundException>(()=>target.ApplyChange(change),"document change waits for missing attachment");
    Check(target.DocumentCursor()==0&&target.Find(document.Id)==null,"missing attachment cannot advance cursor or create incomplete document");
    target.CacheRemoteAttachment(document.Id,file,source.AttachmentEnvelope(file.Id));
    Check(target.Find(document.Id)==null&&target.HasVerifiedAttachment(document.Id,file),"verified attachment is staged without exposing an incomplete document");
    target.ApplyChange(change);Check(target.DocumentCursor()==1&&target.ReadAttachment(document.Id,file).SequenceEqual(File.ReadAllBytes(path)),"document and incremental cursor commit with verified cached attachment");
    target.ApplyChange(change);Check(target.DocumentCursor()==1&&target.ListDocuments().Count==1,"incremental retry is idempotent");
    Throws<InvalidDataException>(()=>target.CacheRemoteAttachment(Guid.NewGuid(),file,source.AttachmentEnvelope(file.Id)),"cached attachment cannot be reassigned to another document");
    var forged=new ArchiveDocument{UserId=user,Title="مرفق لسند آخر"};forged.Attachments.Add(file);
    var forgedPayload=Convert.ToBase64String(new Encryption(key).SealObject(forged,$"{user:N}/document/{forged.Id:N}"));
    Throws<InvalidDataException>(()=>target.ApplyRemote(new(forged.Id,1,forgedPayload,DateTimeOffset.UtcNow),new(){{file.Id,source.AttachmentEnvelope(file.Id)}}),"remote document cannot steal an attachment already associated with another document");
    Check(target.Find(forged.Id)==null&&target.HasVerifiedAttachment(document.Id,file),"rejected attachment reassignment rolls back without damaging original document");
    source.Acknowledge(pending.Operation,new(document.Id,1,pending.Document.Revision));document.Title="تعديل من السيرفر";source.Save(document);var updated=source.NextUpload()!;
    var local=target.Find(document.Id)!;local.Subject="عمل محلي معلق";target.Save(local);
    var next=new DocumentChange(2,new(document.Id,2,updated.EncryptedPayload,DateTimeOffset.UtcNow));
    Throws<InvalidOperationException>(()=>target.ApplyChange(next),"incoming change cannot overwrite pending local work");
    Check(target.DocumentCursor()==1&&target.Find(document.Id)!.Subject=="عمل محلي معلق","conflict rolls back document and cursor together");
    var broken=source.AttachmentEnvelope(file.Id);broken[^1]^=1;Throws<CryptographicException>(()=>target.CacheRemoteAttachment(document.Id,file,broken),"corrupted attachment cannot enter the verified cache");
    Check(target.HasVerifiedAttachment(document.Id,file),"rejected attachment leaves valid cached file intact");
}
using(var reopened=new ArchiveStore(incrementalPath,key,privateAccess))Check(reopened.DocumentCursor()==1,"incremental cursor survives restart");
using(var templates=new ArchiveStore(Path.Combine(root,"templates.db"),key,privateAccess))
{
    var document=new ArchiveDocument{UserId=user,Title="مستند مخصص"};
    document.Layout.FontFamily="Tahoma";document.Layout.FontSize=16;
    document.Layout.Blocks.Add(new(){Kind=LayoutBlockKind.Text,Title="عنوان مخصص",Text="نص عربي",Bold=true,Alignment=LayoutAlignment.Center});
    document.Layout.Blocks.Add(new(){Kind=LayoutBlockKind.Table,Title="تفاصيل",Columns=["البيان","القيمة"],Rows=[["أ","=1+1"],["ب","نص يدوي"]]});
    templates.Save(document,true);
    Check(document.SchemaVersion==2,"customized documents declare the format version needed to preserve layout");
    Check(templates.Find(document.Id)!.Layout.Blocks[1].Rows[0][1]=="=1+1"&&templates.Find(document.Id)!.Layout.FontSize==16,"per-document layout retains table cells and font settings in encrypted storage");
    Check(new ArchiveDocument().Layout.Blocks.Count==0&&new ArchiveDocument().Layout.FontSize==12,"new documents do not inherit another document's customization");
    var copy=LayoutRules.Copy(document.Layout);copy.Blocks[1].Rows[0][1]="نسخة مستقلة";
    Check(document.Layout.Blocks[1].Rows[0][1]=="=1+1","layout editor snapshot does not mutate saved document by shared references");
    var firstAuditIds=templates.History(document.Id).Select(x=>x.Id).ToHashSet();document.Layout=copy;templates.Save(document,reason:"تعديل التنسيق");
    Check(templates.PreviousRevision(templates.History(document.Id).Single(x=>!firstAuditIds.Contains(x.Id)).Id)!.Layout.Blocks[1].Rows[0][1]=="=1+1","correction history retains the previous layout and table cells");
    var pending=templates.NextUpload()!;var decoder=new Encryption(key);var decoded=decoder.OpenObject<ArchiveDocument>(Convert.FromBase64String(pending.EncryptedPayload),$"{user:N}/document/{document.Id:N}");
    Check(decoded.Layout.Blocks[1].Rows[0][1]=="نسخة مستقلة","custom layout travels in the encrypted document synchronization payload");
    var backupPath=Path.Combine(root,"layout.rrbackup");BackupArchive.Write(backupPath,templates,"layout-backup-password");using var backup=new BackupArchive(backupPath,"layout-backup-password");
    Check(backup.Manifest.Documents.Single().Layout.Blocks.Count==2,"backup manifest preserves document customization");
    var beforeRevision=document.Revision;document.Layout.Blocks[1].Rows[0].RemoveAt(1);
    Throws<InvalidDataException>(()=>templates.Save(document,reason:"اختبار"),"malformed additional table cannot enter durable document storage");
    Check(templates.Find(document.Id)!.Revision==beforeRevision&&templates.Find(document.Id)!.Layout.Blocks[1].Rows[0].Count==2,"rejected table edit leaves saved revision intact");
    var invalid=new DocumentLayout{FontFamily="unapproved font"};Throws<InvalidDataException>(()=>LayoutRules.Validate(invalid),"document formatting uses supported font families only");
}
using(var limitStore=new ArchiveStore(Path.Combine(root,"document-limit.db"),key,privateAccess))
{
    var oversized=new ArchiveDocument{UserId=user,Justification=new string('a',3*1024*1024)};
    Throws<InvalidDataException>(()=>limitStore.Save(oversized),"document exceeding synchronization size cannot be saved as an unsendable revision");
    Check(oversized.Revision==0&&limitStore.ListDocuments().Count==0,"oversized document rejection leaves no partial database or revision change");
}
var legacyDocument=JsonSerializer.Deserialize<ArchiveDocument>("{\"Title\":\"legacy\"}")!;Check(legacyDocument.Layout.Blocks.Count==0&&legacyDocument.Layout.FontSize==12,"older documents without layout remain readable with defaults");
var taxed=new ArchiveDocument{Calculation=CalculationMode.LocalArithmetic,Tax=TaxMode.Exclusive};taxed.Lines.Add(new(){Amount=100});Check(ArchiveRules.Calculate(taxed).Total==null,"exclusive tax has no inferred rate");taxed.TaxRate=7;Check(ArchiveRules.Calculate(taxed).Total==107,"explicit tax rate is applied inside document only");
Console.WriteLine($"SUCCESS: {passed} checks. Artifacts: {root}");

sealed class TestClock(DateTimeOffset now):TimeProvider {public DateTimeOffset Now {get;set;}=now;public override DateTimeOffset GetUtcNow()=>Now;}
