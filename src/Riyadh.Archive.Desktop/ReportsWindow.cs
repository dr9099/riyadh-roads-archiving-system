using System.Collections.ObjectModel;
using System.Data;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;
namespace Riyadh.Archive.Desktop;
public sealed class ReportsWindow:Window
{
    readonly ArchiveStore store;readonly AccessPolicy access;readonly DataGrid grid=new(){IsReadOnly=true,AutoGenerateColumns=true,CanUserAddRows=false};readonly ComboBox mode=new(){ItemsSource=new[]{"سجل الأعمال","بنود وأصناف المستندات","مجاميع الموردين","مجاميع الشبكات","مجاميع المشاريع"},SelectedIndex=0,Width=220};readonly ComboBox kind=new(){ItemsSource=new[]{"جميع الأنواع","المشتريات","الطلبات","المستخلصات","العقود"},SelectedIndex=0,Width=150};readonly TextBox search=new(){MinWidth=230};readonly DatePicker from=new(),to=new();readonly TextBlock status=new();List<object?[]> rows=[];string[] headers=[];
    public ReportsWindow(ArchiveStore store,AccessPolicy access)
    {
        this.store=store;this.access=access;Title="تقارير مخصصة";Width=1320;Height=800;WindowStartupLocation=WindowStartupLocation.CenterOwner;var root=new DockPanel{Margin=new(24)};Content=root;var filters=new WrapPanel();DockPanel.SetDock(filters,Dock.Top);root.Children.Add(filters);
        foreach(var (label,element) in new (string,FrameworkElement)[]{("التقرير",mode),("نوع المستند",kind),("من تاريخ المستند",from),("إلى تاريخ المستند",to),("بحث: مورد، صنف، رقم، مشروع أو شبكة",search)}){var p=new StackPanel{Margin=new(0,0,12,10)};p.Children.Add(new TextBlock{Text=label});p.Children.Add(element);filters.Children.Add(p);}
        var buttons=new WrapPanel();DockPanel.SetDock(buttons,Dock.Bottom);root.Children.Add(buttons);DockPanel.SetDock(status,Dock.Bottom);root.Children.Add(status);root.Children.Add(grid);
        void Button(string text,Action action){var b=new Button{Content=text};b.Click+=(_,_)=>{try{action();}catch(Exception e){status.Text=e.Message;}};buttons.Children.Add(b);}
        Button("عرض التقرير",Refresh);Button("Excel",()=>{access.RequireWrite();Refresh();var picker=new SaveFileDialog{Filter="Excel|*.xlsx",FileName="تقرير.xlsx"};if(picker.ShowDialog(this)==true)DocumentOutput.WriteRows(picker.FileName,headers,rows);});
        Button("PDF",()=>{access.RequireWrite();Refresh();var picker=new SaveFileDialog{Filter="PDF|*.pdf",FileName="تقرير.pdf"};if(picker.ShowDialog(this)==true)DocumentOutput.PdfRows(picker.FileName,(string)mode.SelectedItem,headers,rows);});Button("طباعة",()=>{access.RequireWrite();Refresh();DocumentOutput.PrintRows((string)mode.SelectedItem,headers,rows);});Loaded+=(_,_)=>Refresh();
    }
    static string Normalize(string text)=>text.Trim().Normalize().Replace('أ','ا').Replace('إ','ا').Replace('آ','ا').Replace('ى','ي').Replace("ـ","").ToUpperInvariant();
    bool Matches(IEnumerable<object?> values){var text=Normalize(string.Join(" ",values));return Normalize(search.Text).Split(' ',StringSplitOptions.RemoveEmptyEntries).All(text.Contains);}
    void Refresh()
    {
        if(from.SelectedDate>to.SelectedDate)throw new InvalidOperationException("تاريخ البداية يجب ألا يتجاوز النهاية.");
        var documents=store.ListDocuments().Where(d=>(kind.SelectedIndex==0||(int)d.Kind==kind.SelectedIndex-1)&&(!from.SelectedDate.HasValue||d.DocumentDate>=from.SelectedDate)&&(!to.SelectedDate.HasValue||d.DocumentDate<=to.SelectedDate)).ToList();rows=[];
        if(mode.SelectedIndex==0)
        {
            headers=["النوع","اسم العمل","الرقم","التاريخ","المشروع","الشبكة","الطرف","نوع الطلب","الإجمالي","المرفقات"];
            foreach(var d in documents){object?[] values=[ArchiveRules.KindName(d.Kind),d.Title,d.Number,d.DocumentDate?.ToString("yyyy-MM-dd"),d.Project,d.Network,d.Supplier,d.Kind==DocumentKind.Requests?d.RequestType:"",ArchiveRules.Calculate(d).Total,d.Attachments.Count];if(Matches(values.Concat(d.Lines.Select(l=>(object?)l.Item))))rows.Add(values);}
        }
        else if(mode.SelectedIndex==1)
        {
            headers=["المستند","الرقم","التاريخ","المشروع","الشبكة","المورد","الصنف / البيان","الوحدة","التعاقدية","المطلوبة","المستلمة","المبلغ المدخل"];
            foreach(var d in documents)foreach(var l in d.Lines){object?[] values=[d.Title,d.Number,d.DocumentDate?.ToString("yyyy-MM-dd"),d.Project,d.Network,d.Supplier,l.Item,l.Unit,l.Contracted,l.Requested,l.Received,l.Amount];if(Matches(values))rows.Add(values);}
        }
        else
        {
            headers=[mode.SelectedIndex==2?"المورد / الطرف":mode.SelectedIndex==3?"الشبكة":"المشروع","عدد الأعمال","إجمالي المبالغ المحسوبة / المدخلة","أعمال بلا إجمالي","الكميات المستلمة بحسب الوحدة"];
            var selected=documents.Where(d=>Matches(new object?[]{d.Title,d.Number,d.Project,d.Network,d.Supplier}.Concat(d.Lines.Select(l=>(object?)l.Item))));
            foreach(var group in selected.GroupBy(d=>mode.SelectedIndex==2?d.Supplier:mode.SelectedIndex==3?d.Network:d.Project).OrderBy(g=>g.Key))
            {
                var amounts=group.Select(d=>ArchiveRules.Calculate(d).Total).ToArray();var units=group.SelectMany(d=>d.Lines).Where(l=>l.Received.HasValue).GroupBy(l=>l.Unit).Select(g=>$"{g.Sum(l=>l.Received):N2} {(string.IsNullOrWhiteSpace(g.Key)?"دون وحدة":g.Key)}");rows.Add([group.Key,group.Count(),amounts.Any(a=>a.HasValue)?amounts.Sum():null,amounts.Count(a=>!a.HasValue),string.Join(" ؛ ",units)]);
            }
        }
        var table=new DataTable();foreach(var h in headers)table.Columns.Add(h,typeof(object));foreach(var row in rows)table.Rows.Add(row.Select(x=>x??DBNull.Value).ToArray());grid.ItemsSource=table.DefaultView;status.Text=$"{rows.Count} سجل • بيانات حسابك فقط • الكميات ذات الوحدات المختلفة لا تُجمع معاً";
    }
}
