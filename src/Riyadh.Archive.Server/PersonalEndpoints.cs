using System.Text.Json;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Server;
public static class PersonalEndpoints
{
    public static void Map(WebApplication app,Database database,IdentityService identity)
    {
        app.MapGet("/api/personal",(HttpContext context)=>
        {
            var p=identity.Require(context,AccountRole.Employee);using var db=database.Connect();using var cmd=Database.Cmd(db,"SELECT name,revision,payload FROM rr.personal WHERE user_id=@u ORDER BY name",("u",p.Id));using var reader=cmd.ExecuteReader();var rows=new List<RemotePersonal>();while(reader.Read())rows.Add(new(reader.GetString(0),reader.GetInt64(1),reader.GetString(2)));return rows;
        });
        app.MapPut("/api/personal",(PersonalPut input,HttpContext context)=>
        {
            var p=identity.Require(context,AccountRole.Employee);
            if(input.Name is not("notes" or "preferences" or "avatar")||input.OperationId==Guid.Empty||input.EncryptedPayload.Length>8*1024*1024||input.LocalRevision<1||input.ExpectedServerRevision<0)throw new ApiException(400,"بيانات المزامنة الشخصية غير صالحة.");
            using var db=database.Connect();using var tx=db.BeginTransaction();identity.RequireLease(p,db);
            using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(hashtext(@k))",("k",p.Id+"/personal/"+input.Name)))gate.ExecuteNonQuery();
            var hash=Secrets.Hash("personal/"+JsonSerializer.Serialize(input));
            using(var receipt=Database.Cmd(db,"SELECT hash,result FROM rr.receipts WHERE user_id=@u AND operation=@o",("u",p.Id),("o",input.OperationId)))using(var reader=receipt.ExecuteReader())if(reader.Read()){if(reader.GetString(0)!=hash)throw new ApiException(409,"معرف العملية مستخدم لمحتوى آخر.");return Database.ReadJson<PersonalResult>(reader.GetString(1));}
            using var revision=Database.Cmd(db,"SELECT revision FROM rr.personal WHERE user_id=@u AND name=@n",("u",p.Id),("n",input.Name));var current=Convert.ToInt64(revision.ExecuteScalar()??0L);
            if(current!=input.ExpectedServerRevision)throw new ApiException(409,"توجد بيانات شخصية أحدث. راجع تعارض المزامنة من الأعمال المحفوظة.");
            using(var history=Database.Cmd(db,"INSERT INTO rr.personal_versions SELECT user_id,name,revision,payload FROM rr.personal WHERE user_id=@u AND name=@n ON CONFLICT DO NOTHING",("u",p.Id),("n",input.Name)))history.ExecuteNonQuery();
            var result=new PersonalResult(input.Name,current+1,input.LocalRevision);
            using(var put=Database.Cmd(db,"INSERT INTO rr.personal VALUES(@u,@n,@r,@p) ON CONFLICT(user_id,name) DO UPDATE SET revision=excluded.revision,payload=excluded.payload",("u",p.Id),("n",input.Name),("r",result.ServerRevision),("p",input.EncryptedPayload)))put.ExecuteNonQuery();
            using(var receipt=Database.Cmd(db,"INSERT INTO rr.receipts VALUES(@u,@o,@h,@r)",("u",p.Id),("o",input.OperationId),("h",hash),("r",JsonSerializer.Serialize(result))))receipt.ExecuteNonQuery();Database.Audit(db,p.Id,"personal_synced");tx.Commit();return result;
        });
    }
}
