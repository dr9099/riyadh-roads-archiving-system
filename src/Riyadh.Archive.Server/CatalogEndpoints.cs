using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

public static class CatalogEndpoints
{
    public static void Map(WebApplication app, Database database, IdentityService identity)
    {
        app.MapGet("/api/catalog", (HttpContext context) =>
        {
            identity.Require(context, AccountRole.Employee, AccountRole.Administrator);
            using var db=database.Connect();
            using var cmd=Database.Cmd(db,"SELECT id,kind,name,active,used,ARRAY(SELECT network_id FROM rr.supplier_networks WHERE supplier_id=c.id ORDER BY network_id) FROM rr.catalog c ORDER BY kind,name");
            using var reader=cmd.ExecuteReader();var rows=new List<CatalogItem>();
            while(reader.Read())rows.Add(new(reader.GetGuid(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),reader.GetBoolean(4),reader.GetFieldValue<Guid[]>(5)));
            return rows;
        });
        app.MapPut("/api/admin/catalog/{id:guid}", (Guid id,CatalogItem input,HttpContext context) =>
        {
            var actor=identity.Require(context,AccountRole.Administrator);
            if(id==Guid.Empty||input.Id!=id||input.Kind is not ("project" or "network" or "supplier" or "item" or "unit"))throw new ApiException(400,"بيانات القائمة غير صالحة.");
            var networks=(input.NetworkIds??[]).Distinct().Order().ToArray();
            if(networks.Length>200||(input.Kind!="supplier"&&networks.Length!=0))throw new ApiException(400,"ارتباط الشبكات متاح للموردين فقط.");
            if(input.Kind=="supplier"&&networks.Length==0)throw new ApiException(400,"حدد شبكة واحدة على الأقل للمورد.");
            using var db=database.Connect();using var tx=db.BeginTransaction();
            // Serialize catalog mutations so association validation cannot race network removal/type changes.
            using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(78235524)"))gate.ExecuteNonQuery();
            foreach(var network in networks)
            {
                using var check=Database.Cmd(db,"SELECT count(*) FROM rr.catalog WHERE id=@id AND kind='network'",("id",network));
                if(Convert.ToInt32(check.ExecuteScalar())!=1)throw new ApiException(400,"إحدى الشبكات المختارة غير موجودة.");
            }
            using(var referenced=Database.Cmd(db,"SELECT count(*) FROM rr.supplier_networks sn JOIN rr.catalog c ON c.id=sn.network_id WHERE c.id=@id AND (c.kind<>@kind OR c.name<>@name)",("id",id),("kind",input.Kind),("name",input.Name.Trim())))
            {
                if(Convert.ToInt32(referenced.ExecuteScalar())>0)throw new ApiException(409,"الشبكة مرتبطة بمورد؛ لا يمكن تغيير اسمها أو نوعها. يمكن إيقافها وإضافة بديل.");
            }
            using(var update=Database.Cmd(db,"INSERT INTO rr.catalog(id,kind,name,active) VALUES(@id,@k,@n,@a) ON CONFLICT(id) DO UPDATE SET kind=excluded.kind,name=excluded.name,active=excluded.active WHERE rr.catalog.used=false OR (rr.catalog.name=excluded.name AND rr.catalog.kind=excluded.kind)",("id",id),("k",input.Kind),("n",Secrets.Field(input.Name)),("a",input.Active)))
                if(update.ExecuteNonQuery()!=1)throw new ApiException(409,"لا يمكن تعديل اسم أو نوع عنصر مرتبط بأعمال. يمكن إيقافه وإضافة بديل.");
            using(var clear=Database.Cmd(db,"DELETE FROM rr.supplier_networks WHERE supplier_id=@id",("id",id)))clear.ExecuteNonQuery();
            foreach(var network in networks)
            {
                using var link=Database.Cmd(db,"INSERT INTO rr.supplier_networks VALUES(@s,@n)",("s",id),("n",network));link.ExecuteNonQuery();
            }
            Database.Audit(db,actor.Id,"catalog_updated",id);tx.Commit();return Results.NoContent();
        });
        app.MapDelete("/api/admin/catalog/{id:guid}", (Guid id,HttpContext context) =>
        {
            var actor=identity.Require(context,AccountRole.Administrator);using var db=database.Connect();using var tx=db.BeginTransaction();
            using(var gate=Database.Cmd(db,"SELECT pg_advisory_xact_lock(78235524)"))gate.ExecuteNonQuery();
            using(var cmd=Database.Cmd(db,"DELETE FROM rr.catalog WHERE id=@id AND used=false AND NOT EXISTS(SELECT 1 FROM rr.supplier_networks WHERE network_id=@id)",("id",id)))
                if(cmd.ExecuteNonQuery()!=1)throw new ApiException(409,"العنصر مرتبط بأعمال أو بمورد، أو غير موجود. يمكن إيقاف استخدامه.");
            Database.Audit(db,actor.Id,"catalog_deleted",id);tx.Commit();return Results.NoContent();
        });
    }
}
