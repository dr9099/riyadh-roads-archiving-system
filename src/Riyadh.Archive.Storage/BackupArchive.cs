using System.IO.Compression;
using System.Security.Cryptography;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Storage;
// Each attachment is independently authenticated; the archive never materializes all file bytes at once.
public sealed class BackupArchive:IDisposable
{
    readonly ZipArchive zip;readonly byte[] key;readonly Encryption crypto;
    public BackupPayload Manifest{get;}
    public BackupArchive(string path,string password)
    {
        zip=ZipFile.OpenRead(path);
        try{var salt=ReadEntry("salt",16);if(salt.Length!=16)throw new InvalidDataException();key=Rfc2898DeriveBytes.Pbkdf2(password,salt,600000,HashAlgorithmName.SHA256,32);crypto=new(key);Manifest=crypto.OpenObject<BackupPayload>(ReadEntry("manifest.enc",32*1024*1024),"RRBackup.v2/manifest");if(Manifest.Schema!=1)throw new InvalidDataException("إصدار النسخة غير مدعوم.");}
        catch{zip.Dispose();throw;}
    }
    byte[] ReadEntry(string name,long maximum)
    {
        var matches=zip.Entries.Where(e=>e.FullName==name).ToArray();if(matches.Length!=1||matches[0].Length>maximum)throw new InvalidDataException("عنصر نسخة مفقود أو مكرر أو كبير.");using var stream=matches[0].Open();using var memory=new MemoryStream();var buffer=new byte[65536];int read;while((read=stream.Read(buffer))>0){if(memory.Length+read>maximum)throw new InvalidDataException("تجاوز محتوى النسخة الحجم المسموح.");memory.Write(buffer,0,read);}return memory.ToArray();
    }
    public byte[] Attachment(Guid document,Guid id)=>crypto.Open(ReadEntry("files/"+document.ToString("N")+"/"+id.ToString("N")+".enc",70*1024*1024),"RRBackup.v2/"+document+"/"+id);
    public HistoryEnvelope History(Guid id)=>crypto.OpenObject<HistoryEnvelope>(ReadEntry("history/"+id.ToString("N")+".enc",12*1024*1024),"RRBackup.v2/history/"+id);
    public static void Write(string path,ArchiveStore store,string password)
    {
        if(password.Length<12)throw new ArgumentException("استخدم عبارة حماية من 12 حرفاً على الأقل.");var manifest=store.BackupManifest();var salt=RandomNumberGenerator.GetBytes(16);var key=Rfc2898DeriveBytes.Pbkdf2(password,salt,600000,HashAlgorithmName.SHA256,32);var crypto=new Encryption(key);var temp=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var stream=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                using(var zip=new ZipArchive(stream,ZipArchiveMode.Create,true))
                {
                    void Put(string name,byte[] bytes){using var entry=zip.CreateEntry(name,CompressionLevel.NoCompression).Open();entry.Write(bytes);}
                    var encryptedManifest=crypto.SealObject(manifest,"RRBackup.v2/manifest");if(encryptedManifest.Length>32*1024*1024)throw new InvalidOperationException("بيانات فهرس النسخة تتجاوز حد هذا الإصدار. تواصل مع الدعم لتقسيم الأرشيف قبل النسخ.");Put("salt",salt);Put("manifest.enc",encryptedManifest);
                    foreach(var id in manifest.HistoryIds??[])Put("history/"+id.ToString("N")+".enc",crypto.SealObject(store.HistoryEnvelope(id),"RRBackup.v2/history/"+id));
                    foreach(var document in manifest.Documents)foreach(var attachment in document.Attachments)Put("files/"+document.Id.ToString("N")+"/"+attachment.Id.ToString("N")+".enc",crypto.Seal(store.ReadAttachment(document.Id,attachment),"RRBackup.v2/"+document.Id+"/"+attachment.Id));
                }
                stream.Flush(true);
            }
            File.Move(temp,path,true);
        }
        finally{CryptographicOperations.ZeroMemory(key);if(File.Exists(temp))File.Delete(temp);}
    }
    public void Dispose(){zip.Dispose();CryptographicOperations.ZeroMemory(key);}
}
public sealed partial class ArchiveStore
{
    public BackupPayload BackupManifest(){_access.RequireWrite();return new(1,UserId,DateTimeOffset.UtcNow,ListDocuments(),[],ReadPersonal("preferences",new UserPreferences()),ReadPersonal<List<PersonalNote>>("notes",[]),ReadPersonal<byte[]>("avatar",[]),BackupHistoryIds());}
}
