using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

public sealed record InviteRequest(string Phone,string Email);
public sealed record InviteRegistration(string Name,string Phone,string Email,string Password,string Job,string Department,string InviteCode);

public static class InvitationEndpoints
{
    public static void Map(WebApplication app,Database database,IdentityService identity,ServerCrypto crypto)
    {
        app.MapPost("/api/admin/invitations",(InviteRequest input,HttpContext c)=>
        {
            var admin=identity.Require(c,AccountRole.Administrator);
            var phone=Secrets.Phone(input.Phone);var email=Secrets.Email(input.Email);
            using var db=database.Connect();using var tx=db.BeginTransaction();
            using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(hashtext(@u))",("u","invites/"+admin.Id)))gate.ExecuteNonQuery();
            using(var count=Database.Cmd(db,"SELECT count(*) FROM rr.account_invites WHERE issuer=@u AND NOT revoked AND redeemed_by IS NULL AND expires>now()",("u",admin.Id)))
                if(Convert.ToInt64(count.ExecuteScalar())>=200)throw new ApiException(429,"ألغ الدعوات غير المطلوبة قبل إصدار المزيد.");
            using(var existing=Database.Cmd(db,"SELECT count(*) FROM rr.users WHERE phone=@p OR email=@e",("p",phone),("e",email)))
                if(Convert.ToInt64(existing.ExecuteScalar())!=0)throw new ApiException(409,"الهاتف أو البريد مرتبط بحساب موجود.");
            var code=Secrets.Token();var id=Guid.NewGuid();var expires=DateTimeOffset.UtcNow.AddHours(72);
            using(var insert=Database.Cmd(db,"INSERT INTO rr.account_invites(id,hash,phone,email,issuer,expires) VALUES(@id,@h,@p,@e,@u,@x)",("id",id),("h",Secrets.Hash(code)),("p",phone),("e",email),("u",admin.Id),("x",expires)))insert.ExecuteNonQuery();
            Database.Audit(db,admin.Id,"invitation_created",id);tx.Commit();
            return Results.Ok(new{id,code,phone,email,expiresUtc=expires});
        }).RequireRateLimiting("auth");
        app.MapGet("/api/admin/invitations",(HttpContext c)=>
        {
            identity.Require(c,AccountRole.Administrator);using var db=database.Connect();
            using var query=Database.Cmd(db,"SELECT id,phone,email,expires,revoked,redeemed_by IS NOT NULL FROM rr.account_invites ORDER BY created DESC LIMIT 200");
            using var r=query.ExecuteReader();var rows=new List<object>();
            while(r.Read())rows.Add(new{id=r.GetGuid(0),phone=r.GetString(1),email=r.GetString(2),expiresUtc=r.GetDateTime(3),revoked=r.GetBoolean(4),redeemed=r.GetBoolean(5)});
            return rows;
        });
        app.MapDelete("/api/admin/invitations/{id:guid}",(Guid id,HttpContext c)=>
        {
            var admin=identity.Require(c,AccountRole.Administrator);using var db=database.Connect();using var tx=db.BeginTransaction();
            using var update=Database.Cmd(db,"UPDATE rr.account_invites SET revoked=true WHERE id=@id AND redeemed_by IS NULL",("id",id));
            if(update.ExecuteNonQuery()==0)throw new ApiException(404,"الدعوة غير موجودة أو مستخدمة.");
            Database.Audit(db,admin.Id,"invitation_revoked",id);tx.Commit();return Results.NoContent();
        });
        app.MapPost("/api/auth/register-invite",(InviteRegistration input)=>
        {
            var phone=Secrets.Phone(input.Phone);var email=Secrets.Email(input.Email);var password=Secrets.Password(input.Password);
            var name=Secrets.Field(input.Name);var job=Secrets.Field(input.Job);var department=Secrets.Field(input.Department);
            var code=(input.InviteCode??"").Trim().ToUpperInvariant();
            if(!System.Text.RegularExpressions.Regex.IsMatch(code,"^[A-F0-9]{64}$"))throw new ApiException(400,"رمز الدعوة غير صالح.");
            using var db=database.Connect();using var tx=db.BeginTransaction();
            using var find=Database.Cmd(db,"SELECT i.id FROM rr.account_invites i JOIN rr.users u ON u.id=i.issuer WHERE i.hash=@h AND i.phone=@p AND i.email=@e AND NOT i.revoked AND i.redeemed_by IS NULL AND i.expires>now() AND u.role=1 AND NOT u.disabled AND u.approval=1 FOR UPDATE OF i",("h",Secrets.Hash(code)),("p",phone),("e",email));
            if(find.ExecuteScalar() is not Guid invitation)throw new ApiException(400,"الدعوة منتهية أو مستخدمة أو لا تطابق الهاتف والبريد.");
            var user=Guid.NewGuid();IdentityService.Insert(db,user,phone,email,name,job,department,password,AccountRole.Employee,1,false,crypto);
            using(var consume=Database.Cmd(db,"UPDATE rr.account_invites SET redeemed_by=@u WHERE id=@id",("u",user),("id",invitation)))consume.ExecuteNonQuery();
            Database.Audit(db,user,"invitation_redeemed",invitation);tx.Commit();
            return Results.Ok(new{message="تم تفعيل حسابك بدعوة الأدمن. يمكنك تسجيل الدخول."});
        }).RequireRateLimiting("auth");
        app.MapPost("/api/admin/users/{id:guid}/reset-password",(Guid id,HttpContext c)=>
        {
            var admin=identity.Require(c,AccountRole.Administrator);using var db=database.Connect();using var tx=db.BeginTransaction();
            using(var user=Database.Cmd(db,"SELECT id FROM rr.users WHERE id=@id AND role=0 FOR UPDATE",("id",id)))
                if(user.ExecuteScalar() is null)throw new ApiException(404,"حساب الموظف غير موجود.");
            var temporary=Secrets.Token()[..24];
            using(var reset=Database.Cmd(db,"UPDATE rr.users SET password=@p,rotate=true WHERE id=@id",("id",id),("p",Secrets.Password(temporary))))reset.ExecuteNonQuery();
            using(var revoke=Database.Cmd(db,"DELETE FROM rr.sessions WHERE user_id=@id",("id",id)))revoke.ExecuteNonQuery();
            Database.Audit(db,admin.Id,"employee_password_reset",id);tx.Commit();return Results.Ok(new{temporaryPassword=temporary});
        }).RequireRateLimiting("auth");
    }
}
