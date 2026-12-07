using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Desktop;

sealed class TemplateSettingsWindow:Window
{
    readonly TemplateCatalog catalog;
    readonly ListBox templates=new(){DisplayMemberPath="Name",MinWidth=230};
    readonly StackPanel editor=new();
    readonly TextBlock status=new(){TextWrapping=TextWrapping.Wrap,Margin=new(8)};
    DataGrid? fields;
    public TemplateSettingsWindow(TemplateCatalog source,ServerConnection connection)
    {
        catalog=TemplateRules.Copy(source);Title="إعداد قوالب الشركة";Width=1100;Height=780;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new DockPanel{Margin=new(18)};Content=root;
        var footer=new StackPanel();DockPanel.SetDock(footer,Dock.Bottom);root.Children.Add(footer);footer.Children.Add(status);
        var save=new Button{Content="حفظ قوالب الشركة للمستندات الجديدة"};footer.Children.Add(save);
        save.Click+=async(_,_)=>
        {
            save.IsEnabled=false;
            try
            {
                fields?.CommitEdit(DataGridEditingUnit.Cell,true);fields?.CommitEdit(DataGridEditingUnit.Row,true);
                TemplateRules.Validate(catalog);var next=TemplateRules.Copy(catalog);next.Revision=source.Revision+1;
                await connection.Send<object>(HttpMethod.Put,"api/admin/templates",next);DialogResult=true;
            }
            catch(Exception error){status.Text=error is ServerException or InvalidDataException?error.Message:"تعذر حفظ القوالب. احتفظ بهذه الشاشة وأعد المحاولة.";}
            finally{save.IsEnabled=true;}
        };
        var intro=new TextBlock{Text="عدّل حقول كل نموذج وأعمدته ونصوصه الافتراضية. الحقول الإلزامية تُفحص عند الحفظ النهائي فقط؛ المسودات تُحفظ فوراً. المستندات السابقة تحتفظ بإعداداتها.",TextWrapping=TextWrapping.Wrap,Margin=new(8)};
        DockPanel.SetDock(intro,Dock.Top);root.Children.Add(intro);
        DockPanel.SetDock(templates,Dock.Right);root.Children.Add(templates);root.Children.Add(new ScrollViewer{Content=editor,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        templates.SelectionChanged+=(_,_)=>ShowTemplate();templates.ItemsSource=catalog.Templates;templates.SelectedIndex=0;
    }
    void ShowTemplate()
    {
        fields?.CommitEdit(DataGridEditingUnit.Cell,true);fields?.CommitEdit(DataGridEditingUnit.Row,true);
        editor.Children.Clear();if(templates.SelectedItem is not DocumentTemplate template)return;
        editor.Children.Add(new TextBlock{Text=ArchiveRules.KindName(template.Kind)+" • "+template.Variant,FontSize=21});
        var name=new TextBox{Text=template.Name};name.TextChanged+=(_,_)=>{template.Name=name.Text;};editor.Children.Add(name);
        editor.Children.Add(new TextBlock{Text="حقول الأرشفة المطلوبة عند الحفظ النهائي",Margin=new(0,16,0,8)});
        var properties=new WrapPanel();editor.Children.Add(properties);
        foreach(var property in TemplateRules.Properties)
        {
            var check=new CheckBox{Content=property.Value,IsChecked=template.RequiredProperties.Contains(property.Key),IsEnabled=property.Key is not("Title" or "Number" or "Project"),Margin=new(8)};
            check.Click+=(_,_)=>{template.RequiredProperties.Remove(property.Key);if(check.IsChecked==true)template.RequiredProperties.Add(property.Key);};properties.Children.Add(check);
        }
        editor.Children.Add(new TextBlock{Text="أعمدة جدول البنود",Margin=new(0,16,0,8)});var columns=new WrapPanel();editor.Children.Add(columns);
        foreach(var column in TemplateRules.Columns)
        {
            var check=new CheckBox{Content=column.Value,IsChecked=template.LineColumns.Contains(column.Key),IsEnabled=column.Key!="Item",Margin=new(8)};
            check.Click+=(_,_)=>{template.LineColumns.Remove(column.Key);if(check.IsChecked==true)template.LineColumns.Add(column.Key);};columns.Children.Add(check);
        }
        editor.Children.Add(new TextBlock{Text="الحقول الخاصة بالنموذج — الإلزامي لا يحذف من ملف الموظف",Margin=new(0,16,0,8)});
        fields=new DataGrid{ItemsSource=template.Fields,AutoGenerateColumns=false,CanUserAddRows=false,MinHeight=200,MaxHeight=350};
        fields.Columns.Add(new DataGridTextColumn{Header="اسم الحقل",Binding=new Binding("Label"){UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged},Width=new DataGridLength(1,DataGridLengthUnitType.Star)});
        fields.Columns.Add(new DataGridCheckBoxColumn{Header="إلزامي",Binding=new Binding("Required"){UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged},Width=100});editor.Children.Add(fields);
        var actions=new WrapPanel();editor.Children.Add(actions);
        void AddButton(string label,Action action){var button=new Button{Content=label};button.Click+=(_,_)=>{try{action();}catch(Exception error){status.Text=error.Message;}};actions.Children.Add(button);}
        AddButton("إضافة حقل",()=>{if(template.Fields.Count>=80)throw new InvalidOperationException("الحد الأقصى 80 حقلاً.");template.Fields.Add(new());fields.Items.Refresh();});
        AddButton("إزالة الحقل المحدد",()=>{if(fields.SelectedItem is TemplateField field){template.Fields.Remove(field);fields.Items.Refresh();}});
        AddButton("النصوص والجداول الافتراضية",()=>
        {
            var example=new ArchiveDocument{Kind=template.Kind};TemplateRules.Apply(example,template);
            var window=new LayoutEditorWindow(template.Layout,layout=>{template.Layout=LayoutRules.Copy(layout);example.Layout=layout;},()=>DocumentOutput.BuildDocument(example)){Owner=this,Title="تنسيق القالب الافتراضي — لا يعتمد حتى حفظ قوالب الشركة"};window.ShowDialog();
        });
    }
}
