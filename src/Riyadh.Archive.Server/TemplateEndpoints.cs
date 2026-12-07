using Riyadh.Archive.Core;
using System.Text.Json;

namespace Riyadh.Archive.Server;
public static class TemplateEndpoints
{
    public static void Map(WebApplication app,Database database,IdentityService identity)
    {
        app.MapGet("/api/templates",(HttpContext context)=>
        {
            identity.Require(context,AccountRole.Employee,AccountRole.Administrator);
            using var db=database.Connect();using var query=Database.Cmd(db,"SELECT value FROM rr.settings WHERE name='templates'");
            return query.ExecuteScalar() is string json?Database.ReadJson<TemplateCatalog>(json):TemplateRules.Defaults();
        });
        app.MapPut("/api/admin/templates",(TemplateCatalog catalog,HttpContext context)=>
        {
            var actor=identity.Require(context,AccountRole.Administrator);
            try{TemplateRules.Validate(catalog);}catch(InvalidDataException error){throw new ApiException(400,error.Message);}
            var json=JsonSerializer.Serialize(catalog);if(json.Length>500000)throw new ApiException(400,"القوالب تتجاوز الحجم المسموح.");
            using var db=database.Connect();using var transaction=db.BeginTransaction();
            using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(78235524)"))gate.ExecuteNonQuery();
            using(var query=Database.Cmd(db,"SELECT value FROM rr.settings WHERE name='templates'"))
            {
                var current=query.ExecuteScalar() is string saved?Database.ReadJson<TemplateCatalog>(saved).Revision:0;
                if(catalog.Revision!=current+1)throw new ApiException(409,"تغيرت القوالب بواسطة أدمن آخر. أعد فتحها قبل التعديل.");
            }
            using(var save=Database.Cmd(db,"INSERT INTO rr.settings(name,value) VALUES('templates',@v) ON CONFLICT(name) DO UPDATE SET value=excluded.value",("v",json)))save.ExecuteNonQuery();
            Database.Audit(db,actor.Id,"templates_updated");transaction.Commit();return Results.NoContent();
        });
    }
}
