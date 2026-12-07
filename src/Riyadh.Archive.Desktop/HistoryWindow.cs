using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;

namespace Riyadh.Archive.Desktop;

sealed class HistoryWindow:Window
{
    public HistoryWindow(ArchiveStore store,ArchiveDocument current,string userName)
    {
        Title="سجل تعديلات المستند";Width=1100;Height=800;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new DockPanel{Margin=new(18)};var heading=new TextBlock{Text="اختر عملية لعرض البيانات التي سبقتها • صاحب الحساب: "+userName+"\nيشمل السجل التعديلات المحلية والتعديلات التي وصلت بالمزامنة.",TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,12)};DockPanel.SetDock(heading,Dock.Top);root.Children.Add(heading);
        var rows=new DataGrid{ItemsSource=store.History(current.Id),AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,Height=240,SelectionMode=DataGridSelectionMode.Single};
        foreach(var (label,path) in new[]{("الوقت UTC","AtUtc"),("الإصدار","Revision"),("العملية","Action"),("سبب التغيير","Reason"),("هوية المعدّل","UserId")})rows.Columns.Add(new DataGridTextColumn{Header=label,Binding=new Binding(path),Width=new DataGridLength(1,DataGridLengthUnitType.Star)});
        DockPanel.SetDock(rows,Dock.Top);root.Children.Add(rows);var details=new ContentControl();root.Children.Add(details);
        rows.SelectionChanged+=(_,_)=>
        {
            if(rows.SelectedItem is not AuditEntry entry)return;
            var previous=store.PreviousRevision(entry.Id);
            if(previous==null){details.Content=new TextBlock{Text="إنشاء المستند؛ لا توجد بيانات سابقة لهذه العملية.",Margin=new(12)};return;}
            var tabs=new TabControl();var preview=new FlowDocumentScrollViewer{Document=DocumentOutput.BuildDocument(previous),IsToolBarVisible=false};tabs.Items.Add(new TabItem{Header="معاينة النسخة السابقة",Content=preview});
            // Preserve access to every stored value, including fields not printed by a particular template.
            var values=new List<object>();
            foreach(var property in typeof(ArchiveDocument).GetProperties().Where(p=>p.PropertyType!=typeof(System.Collections.ObjectModel.ObservableCollection<LineItem>)&&p.Name is not ("Lines" or "Attachments" or "CustomFields" or "Layout")))
                values.Add(new{Field=Label(property.Name),Value=property.GetValue(previous)?.ToString()??""});
            var fieldGrid=new DataGrid{ItemsSource=values,AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false};fieldGrid.Columns.Add(new DataGridTextColumn{Header="الحقل",Binding=new Binding("Field"),Width=220});fieldGrid.Columns.Add(new DataGridTextColumn{Header="القيمة السابقة",Binding=new Binding("Value"),Width=new DataGridLength(1,DataGridLengthUnitType.Star)});
            tabs.Items.Add(new TabItem{Header="كل الحقول",Content=fieldGrid});
            tabs.Items.Add(new TabItem{Header="البنود",Content=Grid(previous.Lines,[("الصنف","Item"),("الوحدة","Unit"),("التعاقدية","Contracted"),("المطلوبة","Requested"),("المستلمة","Received"),("المبلغ","Amount"),("ملاحظات","Notes")])});
            tabs.Items.Add(new TabItem{Header="الحقول الإضافية",Content=Grid(previous.CustomFields,[("الحقل","Label"),("القيمة","Value")])});
            tabs.Items.Add(new TabItem{Header="فهرس المرفقات السابق",Content=Grid(previous.Attachments,[("الملف","FileName"),("الحجم","Length"),("بصمة الملف","Sha256")])});details.Content=tabs;
        };
        Content=root;if(rows.Items.Count>0)rows.SelectedIndex=0;
    }
    static DataGrid Grid(System.Collections.IEnumerable items,(string Label,string Path)[] columns)
    {var grid=new DataGrid{ItemsSource=items,AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false};foreach(var c in columns)grid.Columns.Add(new DataGridTextColumn{Header=c.Label,Binding=new Binding(c.Path),Width=new DataGridLength(1,DataGridLengthUnitType.Star)});return grid;}
    static string Label(string name)=>name switch
    {"Id"=>"معرف المستند","UserId"=>"هوية صاحب المستند","Kind"=>"نوع المستند","CreatedUtc"=>"وقت الإنشاء UTC","UpdatedUtc"=>"وقت التعديل UTC","Revision"=>"الإصدار","State"=>"الحالة","Calculation"=>"طريقة الحساب","Tax"=>"طريقة الضريبة","TaxRate"=>"نسبة الضريبة","Title"=>"اسم العمل","Number"=>"رقم المستند","Project"=>"المشروع","Network"=>"الشبكة","Supplier"=>"المورد / الطرف","Location"=>"الموقع","Person"=>"الاسم","Nationality"=>"الجنسية","Job"=>"الوظيفة","Subject"=>"الموضوع","Justification"=>"المبررات","RequestType"=>"نوع الطلب","Authorization"=>"رقم التعميد","AuthorizationDate"=>"تاريخ التعميد","DocumentDate"=>"تاريخ المستند","Variant"=>"المسار","TemplateNotes"=>"النص الإضافي","ManualTotal"=>"الإجمالي اليدوي",_=>name};
}
