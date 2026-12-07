using Riyadh.Archive.Core;

namespace Riyadh.Archive.Storage;

public sealed partial class ArchiveStore
{
    public List<HistoryEnvelope> PendingHistory()
    {
        _access.RequireWrite();var result=new List<HistoryEnvelope>();long size=0;
        using var cmd=Command("SELECT h.id,h.document_id,h.payload,h.previous FROM history h WHERE h.user_id=$u AND NOT EXISTS(SELECT 1 FROM history_sync s WHERE s.user_id=h.user_id AND s.id=h.id) ORDER BY h.rowid LIMIT 25",("$u",UserId.ToString()));
        using var reader=cmd.ExecuteReader();
        while(reader.Read())
        {
            var entry=new HistoryEnvelope(Guid.Parse(reader.GetString(0)),Guid.Parse(reader.GetString(1)),Convert.ToBase64String((byte[])reader[2]),reader.IsDBNull(3)?null:Convert.ToBase64String((byte[])reader[3]));
            var length=entry.AuditPayload.Length+(entry.PreviousPayload?.Length??0);if(size+length>8*1024*1024&&result.Count>0)break;
            size+=length;result.Add(entry);
        }
        return result;
    }
    public void AcknowledgeHistory(IEnumerable<HistoryEnvelope> entries)
    {
        _access.RequireUser(UserId);using var tx=_db.BeginTransaction();
        foreach(var entry in entries){using var cmd=Command("INSERT OR IGNORE INTO history_sync VALUES($u,$id)",("$u",UserId.ToString()),("$id",entry.Id.ToString()));cmd.Transaction=tx;cmd.ExecuteNonQuery();}tx.Commit();
    }
    public Guid[] BackupHistoryIds()
    {
        _access.RequireUser(UserId);using var cmd=Command("SELECT id FROM history WHERE user_id=$u ORDER BY rowid",("$u",UserId.ToString()));using var reader=cmd.ExecuteReader();var ids=new List<Guid>();while(reader.Read())ids.Add(Guid.Parse(reader.GetString(0)));return ids.ToArray();
    }
    public HistoryEnvelope HistoryEnvelope(Guid id)
    {
        _access.RequireUser(UserId);using var cmd=Command("SELECT document_id,payload,previous FROM history WHERE user_id=$u AND id=$id",("$u",UserId.ToString()),("$id",id.ToString()));using var reader=cmd.ExecuteReader();if(!reader.Read())throw new InvalidDataException("سجل التعديل غير موجود.");return new(id,Guid.Parse(reader.GetString(0)),Convert.ToBase64String((byte[])reader[1]),reader.IsDBNull(2)?null:Convert.ToBase64String((byte[])reader[2]));
    }
    void ImportHistoryEntry(HistoryEnvelope e,Microsoft.Data.Sqlite.SqliteTransaction tx)
    {
        var payload=Convert.FromBase64String(e.AuditPayload);var previous=e.PreviousPayload==null?null:Convert.FromBase64String(e.PreviousPayload);
        var audit=_crypto.OpenObject<AuditEntry>(payload,Scope("audit",e.Id));
        if(audit.UserId!=UserId||audit.Id!=e.Id||audit.DocumentId!=e.DocumentId)throw new InvalidDataException("هوية سجل التعديلات غير متطابقة.");
        if(previous!=null){var document=_crypto.OpenObject<ArchiveDocument>(previous,Scope("history",e.Id));if(document.Id!=e.DocumentId||document.UserId!=UserId)throw new InvalidDataException("نسخة المستند السابقة غير متطابقة.");}
        using(var existing=Command("SELECT payload,previous FROM history WHERE user_id=$u AND id=$id",("$u",UserId.ToString()),("$id",e.Id.ToString())))
        {
            existing.Transaction=tx;using var reader=existing.ExecuteReader();
            if(reader.Read()&&(!((byte[])reader[0]).SequenceEqual(payload)||reader.IsDBNull(1)!=(previous==null)||previous!=null&&!((byte[])reader[1]).SequenceEqual(previous)))throw new InvalidDataException("سجل التعديلات المستلم يختلف عن السجل المحفوظ.");
        }
        using(var insert=Command("INSERT OR IGNORE INTO history VALUES($id,$u,$d,$p,$old)",("$id",e.Id.ToString()),("$u",UserId.ToString()),("$d",e.DocumentId.ToString()),("$p",payload),("$old",previous))){insert.Transaction=tx;insert.ExecuteNonQuery();}
    }
    public long HistoryCursor(){using var cmd=Command("SELECT sequence FROM history_cursor WHERE user_id=$u",("$u",UserId.ToString()));return Convert.ToInt64(cmd.ExecuteScalar()??0L);}
    public void ApplyHistory(IReadOnlyList<RemoteHistory> rows)
    {
        _access.RequireUser(UserId);using var tx=_db.BeginTransaction();var cursor=HistoryCursor();
        foreach(var remote in rows)
        {
            if(remote.Sequence<=cursor)throw new InvalidDataException("ترتيب سجل التعديلات غير صالح.");
            var e=remote.Entry;ImportHistoryEntry(e,tx);
            using(var mark=Command("INSERT OR IGNORE INTO history_sync VALUES($u,$id)",("$u",UserId.ToString()),("$id",e.Id.ToString()))){mark.Transaction=tx;mark.ExecuteNonQuery();}
            cursor=remote.Sequence;
        }
        using(var state=Command("INSERT INTO history_cursor VALUES($u,$s) ON CONFLICT(user_id) DO UPDATE SET sequence=excluded.sequence",("$u",UserId.ToString()),("$s",cursor))){state.Transaction=tx;state.ExecuteNonQuery();}tx.Commit();
    }
}
