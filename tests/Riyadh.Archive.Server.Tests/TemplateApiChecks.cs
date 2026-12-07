using System.Net;
using System.Net.Http.Json;
using Riyadh.Archive.Core;

static class TemplateApiChecks
{
    public static async Task Run(HttpClient http,AuthResponse employee,AuthResponse admin,Action<bool,string> check)
    {
        async Task<HttpResponseMessage> Send(HttpMethod method,string path,string token,object? body=null)
        {using var request=new HttpRequestMessage(method,path);request.Headers.Authorization=new("Bearer",token);if(body!=null)request.Content=JsonContent.Create(body);return await http.SendAsync(request);}
        using var read=await Send(HttpMethod.Get,"api/templates",employee.Token);read.EnsureSuccessStatusCode();
        var catalog=(await read.Content.ReadFromJsonAsync<TemplateCatalog>())!;
        check(catalog.Templates.Count==13&&catalog.Revision==0,"employee can retrieve the initial configured template catalog");
        catalog.Revision=1;
        using(var denied=await Send(HttpMethod.Put,"api/admin/templates",employee.Token,catalog))check(denied.StatusCode==HttpStatusCode.Forbidden,"employee cannot change company template definitions");
        using(var saved=await Send(HttpMethod.Put,"api/admin/templates",admin.Token,catalog))check(saved.IsSuccessStatusCode,"administrator can save valid company templates");
        using(var stale=await Send(HttpMethod.Put,"api/admin/templates",admin.Token,catalog))check(stale.StatusCode==HttpStatusCode.Conflict,"concurrent stale template editor cannot overwrite current definitions");
        using(var reread=await Send(HttpMethod.Get,"api/templates",employee.Token))check((await reread.Content.ReadFromJsonAsync<TemplateCatalog>())!.Revision==1,"employee template download observes the committed version");
        using(var bypass=await Send(HttpMethod.Put,"api/admin/settings/templates",admin.Token,new{value="{}"}))check(bypass.StatusCode==HttpStatusCode.BadRequest,"generic settings endpoint cannot bypass template validation and version checks");
        catalog.Revision=2;catalog.Templates[0].RequiredProperties.Remove("Project");
        using(var invalid=await Send(HttpMethod.Put,"api/admin/templates",admin.Token,catalog))check(invalid.StatusCode==HttpStatusCode.BadRequest,"server protects mandatory archive properties from malformed template settings");
    }
}
