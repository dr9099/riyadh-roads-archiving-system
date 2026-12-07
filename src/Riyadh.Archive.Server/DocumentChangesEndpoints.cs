using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

public static class DocumentChangesEndpoints
{
    public static void Map(WebApplication app,Database database,IdentityService identity)
    {
        app.MapGet("/api/sync/changes",(HttpContext context)=>
        {
            var actor=identity.Require(context,AccountRole.Employee);
            var supported=int.TryParse(context.Request.Headers["X-Archive-Schema"],out var capability)?capability:2;
            var query=context.Request.Query["after"];
            if(!long.TryParse(query,out var after)||after<0)throw new ApiException(400,"مؤشر المزامنة غير صالح.");
            using var db=database.Connect();
            using(var clock=Database.Cmd(db,"SELECT value FROM rr.document_change_clock WHERE user_id=@u",("u",actor.Id)))
                if(after>Convert.ToInt64(clock.ExecuteScalar()??0L))throw new ApiException(409,"سجل السيرفر أقدم من مؤشر هذا الجهاز. احتفظ بأعمالك وتواصل مع مسؤول التشغيل للتحقق من الاستعادة؛ لم تُحذف بياناتك.");
            // The transactional per-user clock serializes commits, including writes from older clients.
            using var cmd=Database.Cmd(db,"SELECT c.sequence,d.id,d.revision,d.payload,d.updated,coalesce(f.version,1) FROM rr.document_changes c JOIN rr.documents d ON d.user_id=c.user_id AND d.id=c.id LEFT JOIN rr.document_formats f ON f.user_id=d.user_id AND f.id=d.id WHERE c.user_id=@u AND c.sequence>@s ORDER BY c.sequence LIMIT 101",("u",actor.Id),("s",after));
            using var reader=cmd.ExecuteReader();var rows=new List<DocumentChange>();long size=0;bool more=false;
            while(reader.Read())
            {
                var payload=reader.GetString(3);var length=(long)payload.Length+512;
                if(rows.Count==100||(rows.Count>0&&size+length>8*1024*1024)){more=true;break;}
                if(reader.GetInt32(5)>supported)throw new ApiException(426,"حدّث التطبيق لاستقبال المستندات ذات القوالب الجديدة. أعمالك المحفوظة لم تتغير.");
                size+=length;rows.Add(new(reader.GetInt64(0),new(reader.GetGuid(1),reader.GetInt64(2),payload,new DateTimeOffset(reader.GetDateTime(4),TimeSpan.Zero))));
            }
            return new DocumentChangesPage(rows,rows.Count==0?after:rows[^1].Sequence,more);
        });
    }
}
