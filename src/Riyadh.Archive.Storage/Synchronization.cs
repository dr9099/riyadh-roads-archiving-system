using Riyadh.Archive.Core;
using System.Security.Cryptography;
namespace Riyadh.Archive.Storage;
public sealed partial class ArchiveStore
{
    public PendingUpload? NextUpload()
    {
        _access.RequireWrite();using var tx=_db.BeginTransaction();Guid op,id;byte[] bytes;
        using(var cmd=Command("SELECT id,document_id,payload FROM outbox WHERE user_id=$u ORDER BY rowid LIMIT 1",("$u",UserId.ToString())))
        {cmd.Transaction=tx;using var r=cmd.ExecuteReader();if(!r.Read())return null;op=Guid.Parse(r.GetString(0));id=Guid.Parse(r.GetString(1));bytes=(byte[])r[2];}
        using(var mark=Command("UPDATE outbox SET sending=1 WHERE id=$id",("$id",op.ToString()))){mark.Transaction=tx;mark.ExecuteNonQuery();}tx.Commit();
        return new(op,_crypto.OpenObject<ArchiveDocument>(bytes,Scope("document",id)),Convert.ToBase64String(bytes),ServerRevision(id));
    }
    public long ServerRevision(Guid id){using var cmd=Command("SELECT server_revision FROM sync_state WHERE user_id=$u AND document_id=$d",("$u",UserId.ToString()),("$d",id.ToString()));return Convert.ToInt64(cmd.ExecuteScalar()??0L);}
    public void Acknowledge(Guid operation,SyncResult result)
    {
        using var tx=_db.BeginTransaction();using(var state=Command("INSERT INTO sync_state VALUES($u,$d,$r) ON CONFLICT(user_id,document_id) DO UPDATE SET server_revision=excluded.server_revision",("$u",UserId.ToString()),("$d",result.DocumentId.ToString()),("$r",result.ServerRevision))){state.Transaction=tx;state.ExecuteNonQuery();}
        using(var del=Command("DELETE FROM outbox WHERE user_id=$u AND id=$id AND revision=$r",("$u",UserId.ToString()),("$id",operation.ToString()),("$r",result.LocalRevision))){del.Transaction=tx;del.ExecuteNonQuery();}tx.Commit();
    }
    public byte[] AttachmentEnvelope(Guid id)
    {_access.RequireUser(UserId);using var cmd=Command("SELECT payload FROM attachments WHERE user_id=$u AND id=$id",("$u",UserId.ToString()),("$id",id.ToString()));return (byte[])(cmd.ExecuteScalar()??throw new FileNotFoundException());}
    public ArchiveDocument DecodeRemote(RemoteDocument remote){var document=_crypto.OpenObject<ArchiveDocument>(Convert.FromBase64String(remote.EncryptedPayload),Scope("document",remote.DocumentId));if(document.SchemaVersion is <1 or >3)throw new InvalidDataException("المستند يتطلب تحديث التطبيق.");LayoutRules.Validate(document.Layout);TemplateRules.ValidateDocument(document);return document;}
    public void ApplyRemote(RemoteDocument remote,Dictionary<Guid,byte[]> attachments,string? conflictReason=null,long changeCursor=0)
    {
        _access.RequireUser(UserId);var d=DecodeRemote(remote);_access.RequireUser(d.UserId);if(d.Id!=remote.DocumentId)throw new InvalidDataException();
        using var tx=_db.BeginTransaction();
        if(conflictReason!=null)
        {
            _access.RequireWrite();if(string.IsNullOrWhiteSpace(conflictReason))throw new InvalidOperationException("سبب حسم التعارض مطلوب.");
            ArchiveDocument? previous;
            using(var q=Command("SELECT payload FROM documents WHERE user_id=$u AND id=$d",("$u",UserId.ToString()),("$d",d.Id.ToString()))){q.Transaction=tx;previous=q.ExecuteScalar() is byte[] b?_crypto.OpenObject<ArchiveDocument>(b,Scope("document",d.Id)):null;}
            var audit=new AuditEntry(Guid.NewGuid(),UserId,d.Id,"اعتماد نسخة السيرفر",conflictReason,DateTimeOffset.UtcNow,d.Revision);
            using(var h=Command("INSERT INTO history VALUES($id,$u,$d,$p,$old)",("$id",audit.Id.ToString()),("$u",UserId.ToString()),("$d",d.Id.ToString()),("$p",_crypto.SealObject(audit,Scope("audit",audit.Id))),("$old",previous==null?null:_crypto.SealObject(previous,Scope("history",audit.Id))))){h.Transaction=tx;h.ExecuteNonQuery();}
            using(var clear=Command("DELETE FROM outbox WHERE user_id=$u AND document_id=$d",("$u",UserId.ToString()),("$d",d.Id.ToString()))){clear.Transaction=tx;clear.ExecuteNonQuery();}
        }
        using(var pending=Command("SELECT count(*) FROM outbox WHERE user_id=$u AND document_id=$d",("$u",UserId.ToString()),("$d",d.Id.ToString()))){pending.Transaction=tx;if(Convert.ToInt64(pending.ExecuteScalar())>0)throw new InvalidOperationException("توجد تعديلات محلية تحتاج حسم تعارض المزامنة.");}
        foreach(var a in d.Attachments)
        {
            var encrypted=attachments.TryGetValue(a.Id,out var incoming)?incoming:StoredAttachmentEnvelope(d.Id,a.Id);var plain=_crypto.Open(encrypted,Scope("attachment",a.Id));if(plain.LongLength!=a.Length||Convert.ToHexString(SHA256.HashData(plain))!=a.Sha256)throw new InvalidDataException("المرفق المستلم غير سليم.");
            using var file=Command("INSERT INTO attachments VALUES($id,$u,$d,$p) ON CONFLICT(user_id,id) DO UPDATE SET payload=excluded.payload WHERE attachments.document_id=excluded.document_id",("$id",a.Id.ToString()),("$u",UserId.ToString()),("$d",d.Id.ToString()),("$p",encrypted));file.Transaction=tx;if(file.ExecuteNonQuery()!=1)throw new InvalidDataException("المرفق مرتبط بمستند آخر.");
        }
        using(var doc=Command("INSERT INTO documents VALUES($id,$u,$r,$p) ON CONFLICT(user_id,id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload",("$id",d.Id.ToString()),("$u",UserId.ToString()),("$r",d.Revision),("$p",Convert.FromBase64String(remote.EncryptedPayload)))){doc.Transaction=tx;doc.ExecuteNonQuery();}
        using(var state=Command("INSERT INTO sync_state VALUES($u,$d,$r) ON CONFLICT(user_id,document_id) DO UPDATE SET server_revision=excluded.server_revision",("$u",UserId.ToString()),("$d",d.Id.ToString()),("$r",remote.ServerRevision))){state.Transaction=tx;state.ExecuteNonQuery();}if(changeCursor>0)SetDocumentCursor(changeCursor,tx);tx.Commit();
    }
    byte[] StoredAttachmentEnvelope(Guid document,Guid attachment)
    {
        using var cmd=Command("SELECT payload FROM attachments WHERE user_id=$u AND document_id=$d AND id=$id",("$u",UserId.ToString()),("$d",document.ToString()),("$id",attachment.ToString()));
        return cmd.ExecuteScalar() as byte[]??throw new FileNotFoundException("مرفق المزامنة غير موجود محلياً.");
    }
    public bool HasVerifiedAttachment(Guid document,Attachment attachment)
    {
        _access.RequireUser(UserId);
        try{var bytes=_crypto.Open(StoredAttachmentEnvelope(document,attachment.Id),Scope("attachment",attachment.Id));return bytes.LongLength==attachment.Length&&Convert.ToHexString(SHA256.HashData(bytes))==attachment.Sha256;}
        catch(Exception e)when(e is FileNotFoundException or CryptographicException or InvalidDataException){return false;}
    }
    public void CacheRemoteAttachment(Guid document,Attachment attachment,byte[] encrypted)
    {
        _access.RequireUser(UserId);var bytes=_crypto.Open(encrypted,Scope("attachment",attachment.Id));
        if(bytes.LongLength!=attachment.Length||Convert.ToHexString(SHA256.HashData(bytes))!=attachment.Sha256)throw new InvalidDataException("المرفق المستلم غير سليم.");
        // Cache one verified file at a time; an unfinished document never references a partial batch.
        using var cmd=Command("INSERT INTO attachments VALUES($id,$u,$d,$p) ON CONFLICT(user_id,id) DO UPDATE SET payload=excluded.payload WHERE attachments.document_id=excluded.document_id",("$id",attachment.Id.ToString()),("$u",UserId.ToString()),("$d",document.ToString()),("$p",encrypted));
        if(cmd.ExecuteNonQuery()!=1)throw new InvalidDataException("المرفق مرتبط بمستند آخر.");
    }
    public long DocumentCursor()
    {_access.RequireUser(UserId);using var cmd=Command("SELECT sequence FROM document_cursor WHERE user_id=$u",("$u",UserId.ToString()));return Convert.ToInt64(cmd.ExecuteScalar()??0L);}
    void SetDocumentCursor(long sequence,Microsoft.Data.Sqlite.SqliteTransaction? tx=null)
    {
        using var cmd=Command("INSERT INTO document_cursor VALUES($u,$s) ON CONFLICT(user_id) DO UPDATE SET sequence=max(document_cursor.sequence,excluded.sequence)",("$u",UserId.ToString()),("$s",sequence));cmd.Transaction=tx;cmd.ExecuteNonQuery();
    }
    public void ApplyChange(DocumentChange change)
    {
        _access.RequireUser(UserId);if(change.Sequence<=0)throw new InvalidDataException("مؤشر المزامنة غير صالح.");
        var document=DecodeRemote(change.Document);_access.RequireUser(document.UserId);if(document.Id!=change.Document.DocumentId)throw new InvalidDataException();
        if(ServerRevision(document.Id)>=change.Document.ServerRevision){SetDocumentCursor(change.Sequence);return;}
        ApplyRemote(change.Document,[],changeCursor:change.Sequence);
    }
    public void RebaseLocal(Guid id,long serverRevision,string reason)
    {
        _access.RequireWrite();if(string.IsNullOrWhiteSpace(reason))throw new InvalidOperationException("سبب حسم التعارض مطلوب.");var d=Find(id)??throw new InvalidDataException();
        using var tx=_db.BeginTransaction();
        var audit=new AuditEntry(Guid.NewGuid(),UserId,id,"اعتماد النسخة المحلية لحسم تعارض المزامنة",reason,DateTimeOffset.UtcNow,d.Revision);
        using(var h=Command("INSERT INTO history VALUES($id,$u,$d,$p,$old)",("$id",audit.Id.ToString()),("$u",UserId.ToString()),("$d",id.ToString()),("$p",_crypto.SealObject(audit,Scope("audit",audit.Id))),("$old",_crypto.SealObject(d,Scope("history",audit.Id))))){h.Transaction=tx;h.ExecuteNonQuery();}
        using(var clear=Command("DELETE FROM outbox WHERE user_id=$u AND document_id=$d",("$u",UserId.ToString()),("$d",id.ToString()))){clear.Transaction=tx;clear.ExecuteNonQuery();}
        using(var state=Command("INSERT INTO sync_state VALUES($u,$d,$r) ON CONFLICT(user_id,document_id) DO UPDATE SET server_revision=excluded.server_revision",("$u",UserId.ToString()),("$d",id.ToString()),("$r",serverRevision))){state.Transaction=tx;state.ExecuteNonQuery();}
        using(var put=Command("INSERT INTO outbox(id,user_id,document_id,revision,payload) VALUES($o,$u,$d,$r,$p)",("$o",Guid.NewGuid().ToString()),("$u",UserId.ToString()),("$d",id.ToString()),("$r",d.Revision),("$p",_crypto.SealObject(d,Scope("document",id))))){put.Transaction=tx;put.ExecuteNonQuery();}tx.Commit();
    }
}
public sealed record PendingUpload(Guid Operation,ArchiveDocument Document,string EncryptedPayload,long ServerRevision);
