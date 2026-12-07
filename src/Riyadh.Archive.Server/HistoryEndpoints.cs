using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

public static class HistoryEndpoints
{
    public static void Map(WebApplication app,Database database,IdentityService identity)
    {
        app.MapPut("/api/history",(HistoryEnvelope[] entries,HttpContext context)=>
        {
            var actor=identity.Require(context,AccountRole.Employee);
            if(entries.Length is <1 or >25||entries.Sum(x=>(long)(x.AuditPayload?.Length??0)+(x.PreviousPayload?.Length??0))>8*1024*1024)throw new ApiException(400,"حجم دفعة سجل التعديلات غير صالح.");
            using var db=database.Connect();using var tx=db.BeginTransaction();identity.RequireLease(actor,db);
            // Serialize each owner's commits so a download cursor cannot skip an uncommitted lower sequence.
            using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(hashtext(@key))",("key",actor.Id+"/history")))gate.ExecuteNonQuery();
            foreach(var entry in entries)
            {
                if(entry.Id==Guid.Empty||entry.DocumentId==Guid.Empty||string.IsNullOrEmpty(entry.AuditPayload))throw new ApiException(400,"سجل تعديل غير صالح.");
                using var insert=Database.Cmd(db,"INSERT INTO rr.private_history(user_id,id,document_id,audit_payload,previous_payload) VALUES(@u,@id,@d,@a,@p) ON CONFLICT(user_id,id) DO NOTHING",("u",actor.Id),("id",entry.Id),("d",entry.DocumentId),("a",entry.AuditPayload),("p",entry.PreviousPayload));
                if(insert.ExecuteNonQuery()==0)
                {
                    using var check=Database.Cmd(db,"SELECT document_id,audit_payload,previous_payload FROM rr.private_history WHERE user_id=@u AND id=@id",("u",actor.Id),("id",entry.Id));using var reader=check.ExecuteReader();reader.Read();
                    if(reader.GetGuid(0)!=entry.DocumentId||reader.GetString(1)!=entry.AuditPayload||(reader.IsDBNull(2)?null:reader.GetString(2))!=entry.PreviousPayload)throw new ApiException(409,"لا يمكن استبدال سجل تعديل سابق.");
                }
            }
            tx.Commit();return Results.NoContent();
        });
        app.MapGet("/api/history",(HttpContext context)=>
        {
            var actor=identity.Require(context,AccountRole.Employee);var after=long.TryParse(context.Request.Query["after"],out var value)?Math.Max(0,value):0;
            using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT sequence,id,document_id,audit_payload,previous_payload FROM rr.private_history WHERE user_id=@u AND sequence>@s ORDER BY sequence LIMIT 25",("u",actor.Id),("s",after));
            using var reader=cmd.ExecuteReader();var rows=new List<RemoteHistory>();long size=0;
            while(reader.Read())
            {
                var entry=new HistoryEnvelope(reader.GetGuid(1),reader.GetGuid(2),reader.GetString(3),reader.IsDBNull(4)?null:reader.GetString(4));var length=entry.AuditPayload.Length+(entry.PreviousPayload?.Length??0);
                if(size+length>8*1024*1024&&rows.Count>0)break;size+=length;rows.Add(new(reader.GetInt64(0),entry));
            }
            return rows;
        });
    }
}
