using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Server;

internal static class InvitationChecks
{
    internal static async Task Run(HttpClient http,Database database,AuthResponse admin,AuthResponse employee,Action<bool,string> check)
    {
        int requestNumber=0;
        async Task<HttpResponseMessage> Send(HttpMethod method,string path,object? body=null,string? token=null)
        {
            using var request=new HttpRequestMessage(method,path);if(body!=null)request.Content=JsonContent.Create(body);
            // Independent simulated clients keep these functional checks separate from the auth throttle.
            request.Headers.Add("X-Forwarded-For","203.0.113."+Interlocked.Increment(ref requestNumber));
            if(token!=null)request.Headers.Authorization=new("Bearer",token);return await http.SendAsync(request);
        }
        const string phone="+967700000901",email="invite-test@example.invalid",password="invited-password-12345";
        using(var denied=await Send(HttpMethod.Post,"api/admin/invitations",new{phone,email},employee.Token))check(denied.StatusCode==HttpStatusCode.Forbidden,"employee cannot issue invitations");
        using(var denied=await Send(HttpMethod.Post,"api/admin/invitations",new{phone,email}))check(denied.StatusCode==HttpStatusCode.Unauthorized,"anonymous caller cannot issue invitations");
        async Task<(Guid Id,string Code)> Issue(string p,string e)
        {
            using var r=await Send(HttpMethod.Post,"api/admin/invitations",new{phone=p,email=e},admin.Token);r.EnsureSuccessStatusCode();
            using var data=JsonDocument.Parse(await r.Content.ReadAsStringAsync());return(data.RootElement.GetProperty("id").GetGuid(),data.RootElement.GetProperty("code").GetString()!);
        }
        object Registration(string code,string p=phone,string e=email)=>new{name="موظف مدعو",phone=p,email=e,password,job="موظف",department="اختبار",inviteCode=code};
        var invite=await Issue(phone,email);
        using(var db=database.Connect())using(var query=Database.Cmd(db,"SELECT hash FROM rr.account_invites WHERE id=@id",("id",invite.Id)))check((string)query.ExecuteScalar()! == Secrets.Hash(invite.Code),"database stores invitation hash rather than bearer code");
        using(var list=await Send(HttpMethod.Get,"api/admin/invitations",token:admin.Token))check(!(await list.Content.ReadAsStringAsync()).Contains(invite.Code),"invitation list never returns issued codes");
        using(var wrong=await Send(HttpMethod.Post,"api/auth/register-invite",Registration(invite.Code,"+967700000902")))check(wrong.StatusCode==HttpStatusCode.BadRequest,"invitation is bound to normalized phone and email");
        using(var created=await Send(HttpMethod.Post,"api/auth/register-invite",Registration(invite.Code)))check(created.IsSuccessStatusCode,"invitation activates employee without WhatsApp");
        using(var used=await Send(HttpMethod.Post,"api/auth/register-invite",Registration(invite.Code)))check(used.StatusCode==HttpStatusCode.BadRequest,"used invitation cannot be redeemed again");
        var revoked=await Issue("+967700000903","revoked@example.invalid");
        using(var cancel=await Send(HttpMethod.Delete,"api/admin/invitations/"+revoked.Id,token:admin.Token))cancel.EnsureSuccessStatusCode();
        using(var rejected=await Send(HttpMethod.Post,"api/auth/register-invite",Registration(revoked.Code,"+967700000903","revoked@example.invalid")))check(rejected.StatusCode==HttpStatusCode.BadRequest,"revoked invitation is rejected");
        var expired=await Issue("+967700000904","expired@example.invalid");
        using(var db=database.Connect())using(var update=Database.Cmd(db,"UPDATE rr.account_invites SET expires=now()-interval '1 second' WHERE id=@id",("id",expired.Id)))update.ExecuteNonQuery();
        using(var rejected=await Send(HttpMethod.Post,"api/auth/register-invite",Registration(expired.Code,"+967700000904","expired@example.invalid")))check(rejected.StatusCode==HttpStatusCode.BadRequest,"expired invitation is rejected");
        var raced=await Issue("+967700000905","race@example.invalid");
        var concurrent=await Task.WhenAll(Enumerable.Range(0,2).Select(_=>Send(HttpMethod.Post,"api/auth/register-invite",Registration(raced.Code,"+967700000905","race@example.invalid"))));
        check(concurrent.Count(r=>r.IsSuccessStatusCode)==1&&concurrent.Count(r=>r.StatusCode==HttpStatusCode.BadRequest)==1,"concurrent redemptions create exactly one account");foreach(var r in concurrent)r.Dispose();
        var device=Guid.NewGuid();using var login=await Send(HttpMethod.Post,"api/auth/login",new LoginRequest(email,password,device));login.EnsureSuccessStatusCode();var session=(await login.Content.ReadFromJsonAsync<AuthResponse>())!;
        check(session.User.Role==AccountRole.Employee,"invitation cannot grant administrator role");
        using(var forbidden=await Send(HttpMethod.Post,$"api/admin/users/{admin.User.Id}/reset-password",new{},admin.Token))check(forbidden.StatusCode==HttpStatusCode.NotFound,"admin reset cannot target another administrator");
        using(var forbidden=await Send(HttpMethod.Post,$"api/admin/users/{session.User.Id}/reset-password",new{},employee.Token))check(forbidden.StatusCode==HttpStatusCode.Forbidden,"employee cannot reset another password");
        using var reset=await Send(HttpMethod.Post,$"api/admin/users/{session.User.Id}/reset-password",new{},admin.Token);reset.EnsureSuccessStatusCode();using var resetData=JsonDocument.Parse(await reset.Content.ReadAsStringAsync());
        using(var stale=await Send(HttpMethod.Get,"api/catalog",token:session.Token))check(stale.StatusCode==HttpStatusCode.Unauthorized,"admin password reset revokes existing sessions");
        using(var changed=await Send(HttpMethod.Post,"api/auth/login",new LoginRequest(email,resetData.RootElement.GetProperty("temporaryPassword").GetString()!,device)))
            check((await changed.Content.ReadFromJsonAsync<AuthResponse>())!.User.MustChangePassword,"temporary password forces change before accessing work");
    }
}
