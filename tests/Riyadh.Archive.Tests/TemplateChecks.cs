using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;

static class TemplateChecks
{
    public static void Run(string root,byte[] key,Guid user,AccessPolicy access,Action<bool,string> check)
    {
        void Reject(Action action,string label){try{action();}catch(InvalidDataException){check(true,label);return;}catch(InvalidOperationException){check(true,label);return;}throw new Exception("FAIL "+label);}
        var defaults=TemplateRules.Defaults();
        check(defaults.Templates.Count==13&&defaults.Templates.Count(t=>t.Kind==DocumentKind.Requests)==7,"default catalog covers thirteen independent templates and all seven request types");
        var invalid=TemplateRules.Copy(defaults);invalid.Templates[0].RequiredProperties.Remove("Project");Reject(()=>TemplateRules.Validate(invalid),"administrator cannot remove protected project metadata from template");
        invalid=TemplateRules.Copy(defaults);invalid.Templates.RemoveAll(t=>t.Kind==DocumentKind.Requests&&t.RequestType=="أخرى");Reject(()=>TemplateRules.Validate(invalid),"template catalog cannot silently remove an agreed request classification");
        invalid=TemplateRules.Copy(defaults);invalid.Templates[0].LineColumns.Add("Password");Reject(()=>TemplateRules.Validate(invalid),"template columns use an explicit property allowlist");
        var template=defaults.Templates.Last();template.Fields[0].Required=true;
        var document=new ArchiveDocument{UserId=user,Kind=DocumentKind.Requests,Title="طلب مستقل"};TemplateRules.Apply(document,template);
        check(document.SchemaVersion==3&&document.RequestType=="أخرى","new template snapshots declare a compatibility version and request classification");
        template.Fields[0].Label="اسم جديد في إعدادات الشركة";
        check(document.Template!.Fields[0].Label!=template.Fields[0].Label,"company template edits do not change the document snapshot");
        document.Layout.Blocks[0].Title="تخصيص فردي";
        check(template.Layout.Blocks[0].Title!=document.Layout.Blocks[0].Title,"per-file layout changes do not mutate the company default");
        using var store=new ArchiveStore(Path.Combine(root,"template-checks.db"),key,access);
        store.Save(document);check(store.Find(document.Id)!=null,"incomplete required fields do not block crash-safe draft saving");
        var revision=document.Revision;Reject(()=>store.Save(document,true),"final save rejects missing mandatory fields");
        check(store.Find(document.Id)!.Revision==revision,"failed mandatory validation leaves durable revision unchanged");
        document.Number="REQ-1";document.Project="مشروع";document.Person="مقدم الطلب";document.Subject="احتياج";document.Justification="مبرر";document.CustomFields[0].Value="وصف";
        store.Save(document,true);check(store.Find(document.Id)!.State==DocumentState.Saved,"complete configured request can be finalized");
        var field=document.CustomFields[0];document.CustomFields.RemoveAt(0);Reject(()=>store.Save(document,reason:"تصحيح"),"required custom field cannot be removed during correction");document.CustomFields.Insert(0,field);
        document.Template!.Name="قالب مختلف";Reject(()=>store.Save(document,reason:"تصحيح"),"existing document template snapshot cannot be rewritten by local customization");
        var saved=store.Find(document.Id)!;var roundtrip=JsonSerializer.Deserialize<ArchiveDocument>(JsonSerializer.Serialize(saved))!;
        check(roundtrip.Template!.Fields[0].Required&&roundtrip.Template.LineColumns.SequenceEqual(saved.Template!.LineColumns),"required fields and table configuration survive serialization");
        var upload=store.NextUpload()!;check(store.DecodeRemote(new(saved.Id,1,upload.EncryptedPayload,DateTimeOffset.UtcNow)).Template!.Id==saved.Template!.Id,"template snapshot travels inside the authenticated synchronization envelope");
        var legacy=new ArchiveDocument{UserId=user,Kind=DocumentKind.Contracts};store.Save(legacy);check(store.Find(legacy.Id)!.Template==null,"existing documents without templates retain backward-compatible storage");
    }
}
