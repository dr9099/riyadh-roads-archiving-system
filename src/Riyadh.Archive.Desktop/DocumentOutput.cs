using System.Globalization;
using System.IO.Compression;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Desktop;
static class DocumentOutput
{
    public static void WriteRows(string path,string[] headers,List<object?[]> rows)=>WriteWorkbook(path,new[]{headers.Cast<object?>().ToArray()}.Concat(rows).ToList(),"التقرير");
    static FlowDocument RowsFlow(string title,string[] headers,List<object?[]> rows)
    {var flow=NewFlow();flow.FontSize=10;flow.Blocks.Add(new Paragraph(new Run("شركة طرق الرياض للمقاولات — "+title)){FontSize=20,FontWeight=FontWeights.Bold});flow.Blocks.Add(Table(new[]{headers}.Concat(rows.Select(r=>r.Select(v=>v?.ToString()??"").ToArray())).ToList()));return flow;}
    public static void PdfRows(string path,string title,string[] headers,List<object?[]> rows)=>PdfOutput.Write(path,RowsFlow(title,headers,rows),headers.Length>7);
    public static void PrintRows(string title,string[] headers,List<object?[]> rows)=>PrintFlow(RowsFlow(title,headers,rows),title);
    public static void WriteDocument(string path,ArchiveDocument d)
    {
        LayoutRules.Validate(d.Layout);
        List<object?[]> rows=[
            new object?[]{"شركة طرق الرياض للمقاولات"}, ["نوع المستند",ArchiveRules.KindName(d.Kind)], ["اسم العمل",d.Title],
            ["رقم المستند",d.Number], ["تاريخ المستند",d.DocumentDate?.ToString("yyyy-MM-dd")], ["تاريخ الإنشاء",d.CreatedUtc.ToString("O")],
            ["المشروع",d.Project], ["الشبكة",d.Network], ["المورد / الطرف",d.Supplier], ["الموقع",d.Location],
            ["صاحب الطلب",d.Person], ["الجنسية",d.Nationality], ["الوظيفة",d.Job], ["نوع الطلب",d.RequestType],
            ["الموضوع",d.Subject], ["المبررات / الملاحظات",d.Justification], []
        ];
        var columns=TemplateRules.DocumentColumns(d);rows.Add(columns.Select(c=>(object?)TemplateRules.Columns[c]).ToArray());
        rows.AddRange(d.Lines.Select(l=>columns.Select(c=>TemplateRules.Cell(l,c)).ToArray()));
        rows.Add(["الإجمالي",ArchiveRules.Calculate(d).Total]);
        rows.AddRange(d.CustomFields.Select(f=>new object?[]{f.Label,f.Value}));
        rows.Add(["نص إضافي",d.TemplateNotes]);rows.Add(["المرفقات — أسماء فقط"]);
        rows.AddRange(d.Attachments.Select(a=>new object?[]{a.FileName,a.Sha256}));
        foreach(var block in d.Layout.Blocks)
        {
            rows.Add([]);rows.Add([block.Title]);
            if(block.Kind==LayoutBlockKind.Text)rows.Add([block.Text]);
            else{rows.Add(block.Columns.Cast<object?>().ToArray());rows.AddRange(block.Rows.Select(r=>r.Cast<object?>().ToArray()));}
        }
        WriteWorkbook(path,rows,"المستند",d.Layout.FontFamily,d.Layout.FontSize);
    }
    public static void WriteReport(string path,IEnumerable<ArchiveDocument> docs)
    {
        List<object?[]> rows=[ ["النوع","اسم العمل","رقم المستند","تاريخ المستند","المشروع","الشبكة","المورد / الطرف","الإجمالي","عدد المرفقات"] ];
        rows.AddRange(docs.Select(d=>new object?[]{ArchiveRules.KindName(d.Kind),d.Title,d.Number,d.DocumentDate?.ToString("yyyy-MM-dd"),d.Project,d.Network,d.Supplier,ArchiveRules.Calculate(d).Total,d.Attachments.Count}));
        WriteWorkbook(path,rows,"تقرير الأعمال");
    }
    static void WriteWorkbook(string path,List<object?[]> rows,string sheetName,string fontFamily="Arial",int fontSize=12)
    {
        var temporary=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using(var file=new FileStream(temporary,FileMode.CreateNew))
            using(var zip=new ZipArchive(file,ZipArchiveMode.Create))
            {
                Entry(zip,"[Content_Types].xml","""<?xml version="1.0" encoding="utf-8"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/></Types>""");
                Entry(zip,"_rels/.rels","""<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>""");
                Entry(zip,"xl/workbook.xml",$"""<?xml version="1.0" encoding="utf-8"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets><sheet name="{sheetName}" sheetId="1" r:id="rId1"/></sheets></workbook>""");
                Entry(zip,"xl/_rels/workbook.xml.rels","""<?xml version="1.0"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/><Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>""");
                Entry(zip,"xl/styles.xml",$"""<?xml version="1.0"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><fonts count="2"><font><sz val="{fontSize}"/><name val="{fontFamily}"/></font><font><b/><color rgb="FFFFFFFF"/><sz val="{fontSize}"/><name val="{fontFamily}"/></font></fonts><fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FF015895"/><bgColor indexed="64"/></patternFill></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf/></cellStyleXfs><cellXfs count="2"><xf fontId="0" fillId="0" borderId="0" xfId="0" applyAlignment="1"><alignment vertical="top" wrapText="1" readingOrder="2"/></xf><xf fontId="1" fillId="2" borderId="0" xfId="0" applyAlignment="1"><alignment wrapText="1" readingOrder="2"/></xf></cellXfs></styleSheet>""");
                using var stream=zip.CreateEntry("xl/worksheets/sheet1.xml").Open();
                using var xml=XmlWriter.Create(stream,new XmlWriterSettings{Encoding=new System.Text.UTF8Encoding(false)});
                const string ns="http://schemas.openxmlformats.org/spreadsheetml/2006/main";
                xml.WriteStartDocument();xml.WriteStartElement("worksheet",ns);
                xml.WriteStartElement("sheetViews");xml.WriteStartElement("sheetView");xml.WriteAttributeString("workbookViewId","0");xml.WriteAttributeString("rightToLeft","1");xml.WriteEndElement();xml.WriteEndElement();
                xml.WriteStartElement("cols");xml.WriteStartElement("col");xml.WriteAttributeString("min","1");xml.WriteAttributeString("max","12");xml.WriteAttributeString("width","24");xml.WriteAttributeString("customWidth","1");xml.WriteEndElement();xml.WriteEndElement();
                xml.WriteStartElement("sheetData");
                for(int row=0;row<rows.Count;row++)
                {
                    xml.WriteStartElement("row");xml.WriteAttributeString("r",(row+1).ToString(CultureInfo.InvariantCulture));
                    for(int col=0;col<rows[row].Length;col++)
                    {
                        var value=rows[row][col];xml.WriteStartElement("c");xml.WriteAttributeString("r",ColumnName(col)+(row+1));xml.WriteAttributeString("s",row==0?"1":"0");
                        if(value is decimal or int or long){xml.WriteElementString("v",Convert.ToString(value,CultureInfo.InvariantCulture));}
                        else {xml.WriteAttributeString("t","inlineStr");xml.WriteStartElement("is");xml.WriteStartElement("t");xml.WriteAttributeString("xml","space",null,"preserve");xml.WriteString(CleanXml(value?.ToString()??""));xml.WriteEndElement();xml.WriteEndElement();}
                        xml.WriteEndElement();
                    }
                    xml.WriteEndElement();
                }
                xml.WriteEndElement();xml.WriteEndElement();xml.WriteEndDocument();
            }
            File.Move(temporary,path,true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    static string CleanXml(string value)=>new(value.Where(XmlConvert.IsXmlChar).Take(32767).ToArray());
    static string ColumnName(int col){string s="";for(int n=col+1;n>0;n=(n-1)/26)s=(char)('A'+(n-1)%26)+s;return s;}
    static void Entry(ZipArchive zip,string path,string contents){using var w=new StreamWriter(zip.CreateEntry(path).Open(),new System.Text.UTF8Encoding(false));w.Write(contents);}
    public static void Print(Window owner,ArchiveDocument d)
    {PrintFlow(BuildDocument(d),d.Title);}
    public static void Pdf(string path,ArchiveDocument d)=>PdfOutput.Write(path,BuildDocument(d));
    public static void PdfReport(string path,IEnumerable<ArchiveDocument> docs)=>PdfOutput.Write(path,BuildReport(docs));
    internal static FlowDocument BuildDocument(ArchiveDocument d)
    {
        LayoutRules.Validate(d.Layout);var flow=NewFlow();flow.FontFamily=new FontFamily(d.Layout.FontFamily);flow.FontSize=d.Layout.FontSize;flow.Blocks.Add(new BlockUIContainer(new Image{Source=new BitmapImage(new Uri("pack://application:,,,/Assets/Logo.png")),Height=75,HorizontalAlignment=HorizontalAlignment.Right}));
        flow.Blocks.Add(new Paragraph(new Run(ArchiveRules.KindName(d.Kind))){FontSize=23,FontWeight=FontWeights.Bold});
        flow.Blocks.Add(new Paragraph(new Run($"{d.Title}\nرقم المستند: {d.Number}    تاريخ المستند: {d.DocumentDate:yyyy-MM-dd}\nالمشروع: {d.Project}    الشبكة: {d.Network}\nالمورد / الطرف: {d.Supplier}")));
        if(d.Kind==DocumentKind.Requests)flow.Blocks.Add(new Paragraph(new Run($"الاسم: {d.Person}    الجنسية: {d.Nationality}    الوظيفة: {d.Job}\nنوع الطلب: {d.RequestType}")));
        flow.Blocks.Add(new Paragraph(new Run(d.Subject+"\n"+d.Justification)));
        var columns=d.Template?.LineColumns??["Item","Unit","Requested","Received","Amount"];
        var rows=new List<string[]> {columns.Select(c=>TemplateRules.Columns[c]).ToArray()};
        rows.AddRange(d.Lines.Select(l=>columns.Select(c=>TemplateRules.Cell(l,c)?.ToString()??"").ToArray()));flow.Blocks.Add(Table(rows));
        flow.Blocks.Add(new Paragraph(new Run("الإجمالي: "+(ArchiveRules.Calculate(d).Total?.ToString("N2")??"—"))));
        foreach(var f in d.CustomFields)flow.Blocks.Add(new Paragraph(new Run(f.Label+": "+f.Value)));
        flow.Blocks.Add(new Paragraph(new Run(d.TemplateNotes)));
        foreach(var block in d.Layout.Blocks)
        {
            var alignment=block.Alignment switch{LayoutAlignment.Center=>TextAlignment.Center,LayoutAlignment.Left=>TextAlignment.Left,_=>TextAlignment.Right};
            flow.Blocks.Add(new Paragraph(DirectedRun(block.Title)){FlowDirection=FlowDirection.LeftToRight,FontWeight=FontWeights.Bold,TextAlignment=alignment,Margin=new Thickness(0,16,0,6)});
            if(block.Kind==LayoutBlockKind.Text)flow.Blocks.Add(new Paragraph(DirectedRun(block.Text)){FlowDirection=FlowDirection.LeftToRight,TextAlignment=alignment,FontWeight=block.Bold?FontWeights.Bold:FontWeights.Normal});
            else{var table=Table(new[]{block.Columns.ToArray()}.Concat(block.Rows.Select(r=>r.ToArray())).ToList(),alignment);table.FontWeight=block.Bold?FontWeights.Bold:FontWeights.Normal;flow.Blocks.Add(table);}
        }
        if(d.Kind==DocumentKind.Requests&&d.Template==null)flow.Blocks.Add(Table([ ["بيان","الاسم","التوقيع"],["مدير المشروع","",""],["مدير المشاريع","",""],["المدير العام","",""] ]));
        return flow;
    }
    public static void PrintReport(Window owner,IEnumerable<ArchiveDocument> docs)
    {PrintFlow(BuildReport(docs),"تقرير الأعمال");}
    static FlowDocument BuildReport(IEnumerable<ArchiveDocument> docs)
    {
        var flow=NewFlow();flow.Blocks.Add(new Paragraph(new Run("شركة طرق الرياض للمقاولات — تقرير الأعمال")){FontSize=22,FontWeight=FontWeights.Bold});
        var rows=new List<string[]>{new[]{"النوع","المستند","الرقم","المشروع","المورد / الطرف"}};
        rows.AddRange(docs.Select(d=>new[]{ArchiveRules.KindName(d.Kind),d.Title,d.Number,d.Project,d.Supplier}));flow.Blocks.Add(Table(rows));return flow;
    }
    static FlowDocument NewFlow()=>new(){FlowDirection=FlowDirection.RightToLeft,FontFamily=new("Segoe UI"),FontSize=12,PagePadding=new Thickness(35),ColumnWidth=double.PositiveInfinity};
    static Run DirectedRun(string text)=>new(text){FlowDirection=text.Any(c=>c is >= '\u0590' and <= '\u08ff')?FlowDirection.RightToLeft:FlowDirection.LeftToRight};
    static Table Table(List<string[]> rows,TextAlignment? alignment=null)
    {
        var table=new Table{CellSpacing=0};var group=new TableRowGroup();table.RowGroups.Add(group);
        for(int i=0;i<rows[0].Length;i++)table.Columns.Add(new TableColumn());
        for(int i=0;i<rows.Count;i++)
        {
            var row=new TableRow();foreach(var value in rows[i]){var paragraph=new Paragraph(DirectedRun(value));if(alignment.HasValue){paragraph.FlowDirection=FlowDirection.LeftToRight;paragraph.TextAlignment=alignment.Value;}row.Cells.Add(new TableCell(paragraph){Padding=new Thickness(7),BorderBrush=Brushes.LightGray,BorderThickness=new Thickness(0.5),Background=i==0?new SolidColorBrush(Color.FromRgb(234,241,247)):Brushes.White});}group.Rows.Add(row);
        }
        return table;
    }
    static void PrintFlow(FlowDocument flow,string title)
    {
        var dialog=new PrintDialog();if(dialog.ShowDialog()!=true)return;
        flow.PageWidth=dialog.PrintableAreaWidth;flow.PageHeight=dialog.PrintableAreaHeight;dialog.PrintDocument(((IDocumentPaginatorSource)flow).DocumentPaginator,title);
    }
}
