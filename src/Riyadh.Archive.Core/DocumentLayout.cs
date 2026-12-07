using System.Text.Json;

namespace Riyadh.Archive.Core;

public enum LayoutBlockKind { Text, Table }
public enum LayoutAlignment { Right, Center, Left }

public sealed class DocumentLayout
{
    public string FontFamily { get; set; }="Segoe UI";
    public int FontSize { get; set; }=12;
    public List<LayoutBlock> Blocks { get; set; }=[];
}
public sealed class LayoutBlock:Observable
{
    string title="عنصر إضافي";
    public Guid Id { get; set; }=Guid.NewGuid();
    public LayoutBlockKind Kind { get; set; }
    public string Title { get=>title;set=>Set(ref title,value); }
    public string Text { get; set; }="";
    public bool Bold { get; set; }
    public LayoutAlignment Alignment { get; set; }
    public List<string> Columns { get; set; }=[];
    public List<List<string>> Rows { get; set; }=[];
}
public static class LayoutRules
{
    public static readonly string[] Fonts=["Segoe UI","Tahoma","Arial"];
    public static DocumentLayout Copy(DocumentLayout layout)=>JsonSerializer.Deserialize<DocumentLayout>(JsonSerializer.Serialize(layout))!;
    public static void Validate(DocumentLayout layout)
    {
        if(layout==null||!Fonts.Contains(layout.FontFamily)||layout.FontSize is <10 or >24||layout.Blocks==null||layout.Blocks.Count>64)throw new InvalidDataException("تنسيق المستند غير مدعوم: حجم الخط 10–24 وبحد أقصى 64 عنصراً إضافياً.");
        if(layout.Blocks.Any(x=>x==null||x.Id==Guid.Empty)||layout.Blocks.Select(x=>x.Id).Distinct().Count()!=layout.Blocks.Count)throw new InvalidDataException("معرفات عناصر التنسيق غير صالحة أو مكررة.");
        foreach(var block in layout.Blocks)
        {
            if(!Enum.IsDefined(block.Kind)||!Enum.IsDefined(block.Alignment)||block.Title==null||block.Title.Length>500||block.Text==null||block.Text.Length>64000)throw new InvalidDataException("نص أو نوع عنصر التنسيق غير صالح.");
            if(block.Kind==LayoutBlockKind.Table&&(block.Columns==null||block.Columns.Count is <1 or >12||block.Columns.Any(x=>x==null||x.Length>500)||block.Rows==null||block.Rows.Count>2000||block.Rows.Any(x=>x==null||x.Count!=block.Columns.Count||x.Any(c=>c==null||c.Length>16000))))throw new InvalidDataException("الجدول الإضافي يحتاج 1–12 عموداً وبحد أقصى 2000 صف، وبنية خلايا متطابقة.");
        }
    }
}
