using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;
using System.Security.Cryptography;

internal static class RestoreBoundsChecks
{
    internal static void Run(string root,byte[] key,Guid user,AccessPolicy access,Action<bool,string> check)
    {
        using var store=new ArchiveStore(Path.Combine(root,"restore-bounds.db"),key,access);
        void Reject(Action action,string name){try{action();}catch(InvalidDataException){check(true,name);return;}throw new Exception("Expected restore rejection: "+name);}
        BackupPayload Backup(params ArchiveDocument[] documents)=>new(1,user,DateTimeOffset.UtcNow,[..documents],[],new UserPreferences(),[]);
        var valid=new ArchiveDocument{UserId=user,Title="سند صالح"};
        var oversized=new ArchiveDocument{UserId=user,Title=new string('x',3*1024*1024)};
        var backup=Backup(valid,oversized);var selected=new HashSet<Guid>{valid.Id,oversized.Id};
        Reject(()=>store.RestoreSelected(backup,selected,new HashSet<Guid>(),false,"اختبار حدود الاستعادة"),"oversized restored document rejected before synchronization");
        check(store.Find(valid.Id)==null&&store.Find(oversized.Id)==null&&store.PendingCount()==0,"oversized restore leaves no documents or queued partial work");
        Reject(()=>store.RestoreNewOnly(backup),"legacy new-only restore enforces the same document limit");
        check(store.Find(valid.Id)==null&&store.PendingCount()==0,"legacy rejected restore remains atomic");
        store.Save(valid);var revision=valid.Revision;var pending=store.PendingCount();
        oversized.Id=valid.Id;
        Reject(()=>store.RestoreSelected(Backup(oversized),new HashSet<Guid>{valid.Id},new HashSet<Guid>(),false,"اختبار نسخة معطوبة"),"oversized replacement cannot overwrite existing work");
        check(store.Find(valid.Id) is {Title:"سند صالح"} current&&current.Revision==revision&&store.PendingCount()==pending,"rejected replacement preserves current revision and outbox");
        var fileDocument=new ArchiveDocument{UserId=user};var bytes="%PDF-test"u8.ToArray();
        var attachment=new Attachment(Guid.NewGuid(),"test.pdf",Convert.ToHexString(SHA256.HashData(bytes)),bytes.Length,"application/pdf",DateTimeOffset.UtcNow);
        fileDocument.Attachments.Add(attachment with {Length=65L*1024*1024});var reads=0;
        Reject(()=>store.RestoreSelected(Backup(fileDocument),new HashSet<Guid>{fileDocument.Id},new HashSet<Guid>(),false,"اختبار",(_,_)=>{reads++;return bytes;}),"oversized attachment rejected before loading bytes");
        check(reads==0,"oversized attachment does not invoke the archive reader");
        fileDocument.Attachments.Clear();fileDocument.Attachments.Add(attachment);fileDocument.Attachments.Add(attachment);
        Reject(()=>store.RestoreSelected(Backup(fileDocument),new HashSet<Guid>{fileDocument.Id},new HashSet<Guid>(),false,"اختبار",(_,_)=>bytes),"duplicate attachment identities rejected");
        fileDocument.Attachments.RemoveAt(1);reads=0;
        var another=new ArchiveDocument{UserId=user,Title="لا يبقى بعد الفشل"};
        Reject(()=>store.RestoreSelected(Backup(another,fileDocument),new HashSet<Guid>{another.Id,fileDocument.Id},new HashSet<Guid>(),false,"اختبار",(_,_)=>++reads==1?bytes:"%PDF-fail"u8.ToArray()),"attachment is revalidated at the actual write boundary");
        check(store.Find(another.Id)==null&&store.Find(fileDocument.Id)==null&&store.PendingCount()==pending,"changed attachment rolls back the entire selected restore");
    }
}
