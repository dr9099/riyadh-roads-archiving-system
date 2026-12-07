using Riyadh.Archive.Core;
using System.Security.Cryptography;
namespace Riyadh.Archive.Storage;
public sealed partial class ArchiveStore
{
    static byte[] SerializeForSync(ArchiveDocument document)
    {
        var bytes=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(document);
        if(bytes.Length>3*1024*1024-64)throw new InvalidDataException("بيانات هذا المستند تجاوزت حجم المزامنة المسموح. اختصر النصوص أو قسّم الجداول على مستندات مستقلة؛ المرفقات تحفظ منفصلة عن هذا الحد.");
        return bytes;
    }
    void ValidateRestoredDocument(ArchiveDocument document)
    {
        _access.RequireUser(document.UserId);
        LayoutRules.Validate(document.Layout);TemplateRules.ValidateDocument(document,document.State==DocumentState.Saved);
        if(document.SchemaVersion is <1 or >3)throw new InvalidDataException("المستند في النسخة يحتاج تحديث التطبيق.");
        if(document.Attachments.Select(a=>a.Id).Distinct().Count()!=document.Attachments.Count)throw new InvalidDataException("معرفات مرفقات مكررة في النسخة.");
        if(document.Attachments.Any(a=>a.Length is <1 or >64L*1024*1024))throw new InvalidDataException("حجم مرفق في النسخة خارج الحد المسموح (64 ميجابايت).");
        _=SerializeForSync(document);
    }
    static void ValidateRestoredAttachment(Attachment attachment,byte[] bytes)
    {
        if(bytes.LongLength is <1 or >64L*1024*1024||bytes.LongLength!=attachment.Length||Convert.ToHexString(SHA256.HashData(bytes))!=attachment.Sha256)
            throw new InvalidDataException("مرفق غير سليم في النسخة.");
    }
    public int RestoreSelected(BackupPayload backup,IReadOnlySet<Guid> selectedDocuments,IReadOnlySet<Guid> selectedNotes,bool restorePreferences,string reason,Func<Guid,Guid,byte[]>? readAttachment=null,Func<Guid,HistoryEnvelope>? readHistory=null)
    {
        _access.RequireWrite();PreviewRestore(backup);
        if(string.IsNullOrWhiteSpace(reason))throw new InvalidOperationException("سبب الاستعادة مطلوب.");
        var documents=backup.Documents.Where(d=>selectedDocuments.Contains(d.Id)).ToList();
        byte[] Bytes(Guid document,Guid attachment)=>readAttachment!=null?readAttachment(document,attachment):backup.Attachments.Single(x=>x.DocumentId==document&&x.Id==attachment).Bytes;
        if(documents.Select(d=>d.Id).Distinct().Count()!=documents.Count)throw new InvalidDataException("معرفات مكررة في النسخة.");
        foreach(var d in documents)
        {
            ValidateRestoredDocument(d);
            foreach(var a in d.Attachments)ValidateRestoredAttachment(a,Bytes(d.Id,a.Id));
        }
        var existing=documents.ToDictionary(d=>d.Id,d=>Find(d.Id));
        var notes=ReadPersonal<List<PersonalNote>>("notes",[]);
        foreach(var note in backup.Notes.Where(n=>selectedNotes.Contains(n.Id))){notes.RemoveAll(n=>n.Id==note.Id);notes.Add(note);}
        using var tx=_db.BeginTransaction();
        foreach(var source in documents)
        {
            // Clone to leave the preview and original backup unchanged.
            var d=System.Text.Json.JsonSerializer.Deserialize<ArchiveDocument>(System.Text.Json.JsonSerializer.Serialize(source))!;
            var previous=existing[d.Id];d.CreatedUtc=previous?.CreatedUtc??d.CreatedUtc;d.Revision=(previous?.Revision??0)+1;d.UpdatedUtc=DateTimeOffset.UtcNow;
            var audit=new AuditEntry(Guid.NewGuid(),UserId,d.Id,"استعادة نسخة مختارة",reason,DateTimeOffset.UtcNow,d.Revision);
            using(var h=Command("INSERT INTO history VALUES($id,$u,$d,$p,$old)",("$id",audit.Id.ToString()),("$u",UserId.ToString()),("$d",d.Id.ToString()),("$p",_crypto.SealObject(audit,Scope("audit",audit.Id))),("$old",previous==null?null:_crypto.SealObject(previous,Scope("history",audit.Id))))){h.Transaction=tx;h.ExecuteNonQuery();}
            foreach(var a in d.Attachments)
            {
                var bytes=Bytes(d.Id,a.Id);
                ValidateRestoredAttachment(a,bytes);
                using var put=Command("INSERT INTO attachments VALUES($id,$u,$d,$p) ON CONFLICT(user_id,id) DO UPDATE SET payload=excluded.payload WHERE attachments.document_id=excluded.document_id",("$id",a.Id.ToString()),("$u",UserId.ToString()),("$d",d.Id.ToString()),("$p",_crypto.Seal(bytes,Scope("attachment",a.Id))));put.Transaction=tx;if(put.ExecuteNonQuery()!=1)throw new InvalidDataException("معرف المرفق مرتبط بسند آخر.");
            }
            var payload=_crypto.Seal(SerializeForSync(d),Scope("document",d.Id));
            using(var put=Command("INSERT INTO documents VALUES($id,$u,$r,$p) ON CONFLICT(user_id,id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload",("$id",d.Id.ToString()),("$u",UserId.ToString()),("$r",d.Revision),("$p",payload))){put.Transaction=tx;put.ExecuteNonQuery();}
            using(var compact=Command("DELETE FROM outbox WHERE user_id=$u AND document_id=$d AND sending=0",("$u",UserId.ToString()),("$d",d.Id.ToString()))){compact.Transaction=tx;compact.ExecuteNonQuery();}
            using(var put=Command("INSERT INTO outbox(id,user_id,document_id,revision,payload) VALUES($o,$u,$d,$r,$p)",("$o",Guid.NewGuid().ToString()),("$u",UserId.ToString()),("$d",d.Id.ToString()),("$r",d.Revision),("$p",payload))){put.Transaction=tx;put.ExecuteNonQuery();}
        }
        if(backup.HistoryIds is {Length:>0})
        {
            if(readHistory==null)throw new InvalidDataException("قارئ سجل النسخة مطلوب لاستعادة التاريخ.");
            if(backup.HistoryIds.Distinct().Count()!=backup.HistoryIds.Length)throw new InvalidDataException("معرفات سجل مكررة في النسخة.");
            foreach(var id in backup.HistoryIds){var entry=readHistory(id);if(entry.Id!=id)throw new InvalidDataException("معرف سجل النسخة غير متطابق.");if(selectedDocuments.Contains(entry.DocumentId))ImportHistoryEntry(entry,tx);}
        }
        void Personal<T>(string name,T value){using var put=Command("INSERT INTO personal VALUES($u,$n,$p) ON CONFLICT(user_id,name) DO UPDATE SET payload=excluded.payload",("$u",UserId.ToString()),("$n",name),("$p",_crypto.SealObject(value,$"{UserId:N}/personal/{name}")));put.Transaction=tx;put.ExecuteNonQuery();MarkPersonalChanged(name,tx);}
        if(selectedNotes.Count>0)Personal("notes",notes);if(restorePreferences){Personal("preferences",backup.Preferences);if(backup.Avatar!=null)Personal("avatar",backup.Avatar);}
        tx.Commit();return documents.Count;
    }
}
