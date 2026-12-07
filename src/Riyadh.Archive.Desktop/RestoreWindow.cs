using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;
namespace Riyadh.Archive.Desktop;
public sealed class RestoreWindow:Window
{
    public RestoreWindow(ArchiveStore store,BackupPayload backup,Func<Guid,Guid,byte[]>? readAttachment=null,Func<Guid,HistoryEnvelope>? readHistory=null)
    {
        Title="معاينة ودمج النسخة الاحتياطية";Width=1050;Height=760;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new DockPanel{Margin=new(24)};var bottom=new StackPanel();DockPanel.SetDock(bottom,Dock.Bottom);root.Children.Add(bottom);
        var reason=new TextBox{Text="استعادة من نسخة احتياطية"};var prefs=new CheckBox{Content="استعادة الإعدادات الشخصية من النسخة بدلاً من الحالية",Margin=new(0,12,0,12)};bottom.Children.Add(prefs);bottom.Children.Add(reason);var status=new TextBlock{TextWrapping=TextWrapping.Wrap};bottom.Children.Add(status);
        var docs=store.PreviewRestore(backup).Select(c=>new RestoreRow(c.Document.Id,c.Document.Title,c.Disposition,c.Document.UpdatedUtc,c.Disposition=="جديد")).ToList();
        var existing=store.ReadPersonal<List<PersonalNote>>("notes",[]);var notes=backup.Notes.Select(n=>new RestoreRow(n.Id,n.Title,existing.All(x=>x.Id!=n.Id)?"جديد":"موجود — الاختيار يستبدل الملاحظة",n.UpdatedUtc,existing.All(x=>x.Id!=n.Id))).ToList();
        var tabs=new TabControl();root.Children.Add(tabs);tabs.Items.Add(new TabItem{Header="الأعمال",Content=Grid(docs)});tabs.Items.Add(new TabItem{Header="الملاحظات والتذكيرات",Content=Grid(notes)});
        var apply=new Button{Content="استعادة العناصر المحددة"};bottom.Children.Add(apply);apply.Click+=(_,_)=>
        {
            try
            {
                var chosen=docs.Where(x=>x.Selected).Select(x=>x.Id).ToHashSet();var selectedNotes=notes.Where(x=>x.Selected).Select(x=>x.Id).ToHashSet();
                if(docs.Any(x=>x.Selected&&x.State.StartsWith("تعارض"))&&MessageBox.Show(this,"سيُعتمد محتوى النسخة للعناصر المتعارضة المحددة. تبقى القيم السابقة في سجل تعديلات المستند. متابعة؟","حسم التعارضات المحددة",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
                var count=store.RestoreSelected(backup,chosen,selectedNotes,prefs.IsChecked==true,reason.Text,readAttachment,readHistory);status.Text=$"تمت استعادة {count} مستند و{selectedNotes.Count} ملاحظة. سيتم إرسال الأعمال في المزامنة التالية.";apply.IsEnabled=false;
            }
            catch(Exception e){status.Text="لم تكتمل الاستعادة: "+e.Message;}
        };Content=root;
    }
    static DataGrid Grid(List<RestoreRow> rows)
    {
        var g=new DataGrid{ItemsSource=rows,AutoGenerateColumns=false,CanUserAddRows=false};g.Columns.Add(new DataGridCheckBoxColumn{Header="اختيار",Binding=new Binding("Selected"){UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged}});
        foreach(var c in new[]{("العنوان","Title"),("حالة المقارنة","State"),("تاريخ النسخة","At")})g.Columns.Add(new DataGridTextColumn{Header=c.Item1,Binding=new Binding(c.Item2),IsReadOnly=true,Width=new DataGridLength(1,DataGridLengthUnitType.Star)});return g;
    }
}
public sealed class RestoreRow(Guid id,string title,string state,DateTimeOffset at,bool selected){public Guid Id{get;}=id;public string Title{get;}=title;public string State{get;}=state;public DateTimeOffset At{get;}=at;public bool Selected{get;set;}=selected;}
