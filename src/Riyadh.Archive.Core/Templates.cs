using System.Text.Json;

namespace Riyadh.Archive.Core;

public sealed class TemplateField
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Label { get; set; } = "حقل جديد";
    public bool Required { get; set; }
}
public sealed class DocumentTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "قالب جديد";
    public DocumentKind Kind { get; set; }
    public string Variant { get; set; } = "";
    public string RequestType { get; set; } = "أخرى";
    public List<string> RequiredProperties { get; set; } = ["Title", "Number", "Project"];
    public List<string> LineColumns { get; set; } = ["Item", "Unit", "Amount", "Notes"];
    public List<TemplateField> Fields { get; set; } = [];
    public DocumentLayout Layout { get; set; } = new();
}
public sealed class TemplateCatalog
{
    public int Revision { get; set; }
    public List<DocumentTemplate> Templates { get; set; } = [];
}
public static class TemplateRules
{
    public static readonly Dictionary<string,string> Properties = new()
    {
        ["Title"]="اسم العمل", ["Number"]="رقم المستند", ["Project"]="المشروع", ["DocumentDate"]="تاريخ المستند",
        ["Supplier"]="المورد / الطرف", ["Network"]="الشبكة", ["Person"]="صاحب الطلب", ["Nationality"]="الجنسية",
        ["Job"]="الوظيفة", ["Subject"]="الموضوع", ["Justification"]="المبررات / الملاحظات"
    };
    public static readonly Dictionary<string,string> Columns = new()
    { ["Item"]="الصنف / البيان", ["Unit"]="الوحدة", ["Contracted"]="التعاقدية", ["Requested"]="المطلوبة", ["Received"]="المستلمة", ["Amount"]="المبلغ المدخل", ["Notes"]="ملاحظات" };
    public static T Copy<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value))!;
    public static void Validate(DocumentTemplate template)
    {
        if(template==null||string.IsNullOrWhiteSpace(template.Id)||template.Id.Length>80||string.IsNullOrWhiteSpace(template.Name)||template.Name.Length>150||!Enum.IsDefined(template.Kind)||template.Variant==null||template.Variant.Length>150||!ArchiveRules.RequestTypes.Contains(template.RequestType))throw new InvalidDataException("تعريف القالب غير صالح.");
        if(template.RequiredProperties==null||template.RequiredProperties.Count>Properties.Count||template.RequiredProperties.Any(x=>x==null||!Properties.ContainsKey(x))||new[]{"Title","Number","Project"}.Any(x=>!template.RequiredProperties.Contains(x)))throw new InvalidDataException("اسم العمل ورقم المستند والمشروع حقول أرشفة محمية.");
        if(template.LineColumns==null||!template.LineColumns.Contains("Item")||template.LineColumns.Count>Columns.Count||template.LineColumns.Distinct().Count()!=template.LineColumns.Count||template.LineColumns.Any(x=>x==null||!Columns.ContainsKey(x)))throw new InvalidDataException("أعمدة البنود غير صالحة؛ البيان مطلوب.");
        if(template.Fields==null||template.Fields.Count>80||template.Fields.Any(x=>x==null||x.Id==Guid.Empty||string.IsNullOrWhiteSpace(x.Label)||x.Label.Length>150)||template.Fields.Select(x=>x.Id).Distinct().Count()!=template.Fields.Count)throw new InvalidDataException("حقول القالب غير صالحة أو مكررة.");
        LayoutRules.Validate(template.Layout);
    }
    public static void Validate(TemplateCatalog catalog)
    {
        if(catalog==null||catalog.Revision<0||catalog.Templates==null||catalog.Templates.Count is <1 or >100||catalog.Templates.Any(x=>x==null)||catalog.Templates.Select(x=>x.Id).Distinct().Count()!=catalog.Templates.Count)throw new InvalidDataException("قائمة القوالب غير صالحة.");
        foreach(var template in catalog.Templates)Validate(template);
        if(Enum.GetValues<DocumentKind>().Any(k=>!catalog.Templates.Any(t=>t.Kind==k))||ArchiveRules.RequestTypes.Any(r=>!catalog.Templates.Any(t=>t.Kind==DocumentKind.Requests&&t.RequestType==r)))throw new InvalidDataException("احتفظ بقالب لكل مساحة عمل ولكل نوع طلب من الأنواع السبعة.");
    }
    public static void Apply(ArchiveDocument document,DocumentTemplate template)
    {
        Validate(template); if(document.Revision!=0||document.Template!=null||document.Kind!=template.Kind)throw new InvalidOperationException("يُختار القالب عند إنشاء العمل فقط.");
        document.Template=Copy(template); document.SchemaVersion=3; document.Variant=template.Variant;document.RequestType=template.RequestType;
        document.Layout=LayoutRules.Copy(template.Layout);
        foreach(var field in template.Fields)document.CustomFields.Add(new(){Id=field.Id,Label=field.Label});
    }
    public static void ValidateDocument(ArchiveDocument document,bool final=false)
    {
        if(document.Template is not {} template)return;
        Validate(template);
        if(template.Kind!=document.Kind||template.Kind==DocumentKind.Requests&&template.RequestType!=document.RequestType)throw new InvalidDataException("نوع المستند لا يطابق قالبه المحفوظ.");
        foreach(var required in template.Fields.Where(x=>x.Required))
        {
            var fields=document.CustomFields.Where(x=>x.Id==required.Id).ToList();
            if(fields.Count!=1||fields[0].Label!=required.Label)throw new InvalidDataException("لا يمكن حذف أو تغيير اسم الحقل المحمي: "+required.Label);
            if(final&&string.IsNullOrWhiteSpace(fields[0].Value))throw new InvalidDataException("أكمل الحقل المطلوب: "+required.Label);
        }
        if(final)foreach(var property in template.RequiredProperties)
        {
            var value=typeof(ArchiveDocument).GetProperty(property)!.GetValue(document);
            if(value==null||value is string text&&string.IsNullOrWhiteSpace(text))throw new InvalidDataException("أكمل الحقل المطلوب: "+Properties[property]);
        }
    }
    public static IReadOnlyList<string> DocumentColumns(ArchiveDocument document)=>document.Template?.LineColumns??Columns.Keys.ToList();
    public static object? Cell(LineItem line,string key)=>typeof(LineItem).GetProperty(key)!.GetValue(line);
    public static TemplateCatalog Defaults()
    {
        var catalog=new TemplateCatalog();
        void Add(string id,string name,DocumentKind kind,string variant,string[] fields,string request="أخرى")
        {
            var t=new DocumentTemplate{Id=id,Name=name,Kind=kind,Variant=variant,RequestType=request,Fields=fields.Select(label=>new TemplateField{Label=label}).ToList()};
            if(kind==DocumentKind.Supplies)t.LineColumns=Columns.Keys.ToList();
            if(kind==DocumentKind.Requests){t.RequiredProperties.AddRange(["Person","Subject","Justification"]);t.Layout.Blocks.Add(new(){Kind=LayoutBlockKind.Table,Title="الاعتمادات الورقية",Columns=["الصفة","الاسم","التوقيع"],Rows=[["مدير المشروع","",""],["مدير المشاريع","",""],["المدير العام","",""]]});}
            catalog.Templates.Add(t);
        }
        Add("supplies","سند تسليم / توريد",DocumentKind.Supplies,"سند تسليم / توريد",["مرجع أمر الشراء","اسم المستلم","ملاحظات حالة التسليم"]);
        Add("claims-detail","مستخلص — أرشفة تفصيلية",DocumentKind.Claims,"أرشفة تفصيلية",["نوع المستخلص / الطرف","رقم العقد المرجعي","رقم المستخلص","الفترة من","الفترة إلى","طريقة الكميات","قيمة الأعمال السابقة","قيمة أعمال الفترة","الاستقطاعات المدخلة","صافي المستخلص المدخل"]);
        Add("claims-prepare","مستخلص — إعداد مستقل",DocumentKind.Claims,"إعداد مستخلص",["نوع المستخلص / الطرف","رقم العقد المرجعي","رقم المستخلص","الفترة من","الفترة إلى","طريقة الكميات","ملخص الأعمال المنفذة","الاستقطاعات المدخلة","صافي المستخلص المدخل"]);
        Add("contracts-basic","عقد — أرشفة أساسية",DocumentKind.Contracts,"أرشفة أساسية",["نوع العقد","الطرف الأول","الطرف الثاني","موضوع العقد","بداية العقد","نهاية العقد","القيمة المدخلة","حالة العقد"]);
        Add("contracts-detail","عقد — أرشفة تفصيلية",DocumentKind.Contracts,"أرشفة تفصيلية",["نوع العقد","الطرف الأول","الطرف الثاني","نطاق الأعمال","بداية العقد","نهاية العقد","مدة التنفيذ","شروط الدفع","الضمانات","مرجع الملاحق"]);
        Add("contracts-prepare","عقد — إعداد مستقل",DocumentKind.Contracts,"إعداد عقد",["نوع العقد","الطرف الأول","صفة ممثل الطرف الأول","الطرف الثاني","صفة ممثل الطرف الثاني","نطاق الأعمال","مدة التنفيذ","شروط الدفع","الضمانات","ملاحظات الشروط"]);
        string[][] requestFields=[["المبلغ المطلوب","الغرض من السلفة","ملاحظات السداد"],["موقع التسليم","الموعد المطلوب","ملاحظات التوريد"],["الجهة المستفيدة","المبلغ المطلوب","مرجع الاستحقاق"],["القيمة الحالية","القيمة المقترحة","تاريخ السريان المقترح"],["مستلم العهدة","المبلغ المطلوب","الغرض من العهدة","موعد التسوية المقترح"],["المستفيد","قيمة المكافأة المقترحة","الفترة المعنية"],["وصف الاحتياج","الموعد المطلوب"]];
        for(int i=0;i<ArchiveRules.RequestTypes.Length;i++)Add("request-"+i,"طلب "+ArchiveRules.RequestTypes[i],DocumentKind.Requests,"نموذج طلب",requestFields[i],ArchiveRules.RequestTypes[i]);
        Validate(catalog);return catalog;
    }
}
