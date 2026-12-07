using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Desktop;

sealed class LayoutEditorWindow:Window
{
    readonly DocumentLayout layout;
    readonly Action<DocumentLayout> persist;
    readonly ListBox blocks=new(){DisplayMemberPath="Title"};
    readonly ContentControl detail=new();
    readonly TextBlock status=new(){Text="التغييرات تحفظ تلقائياً لهذا المستند فقط.",TextWrapping=TextWrapping.Wrap,Margin=new(8)};
    readonly Grid editor=new();bool building,failed;
    public LayoutEditorWindow(DocumentLayout source,Action<DocumentLayout> persist,Func<FlowDocument> preview)
    {
        LayoutRules.Validate(source);layout=LayoutRules.Copy(source);this.persist=persist;
        Title="تنسيق المستند الحالي";Width=1150;Height=800;MinWidth=850;MinHeight=600;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new DockPanel{Margin=new(18)};var footer=new StackPanel();DockPanel.SetDock(footer,Dock.Bottom);footer.Children.Add(status);
        footer.Children.Add(Button("إغلاق",Close));root.Children.Add(footer);
        var header=new StackPanel();DockPanel.SetDock(header,Dock.Top);root.Children.Add(header);
        header.Children.Add(new TextBlock{Text="حقول الأرشفة وشعار الشركة محفوظة. الأدوات التالية تخص العناصر الإضافية لهذا الملف.",TextWrapping=TextWrapping.Wrap,Margin=new(8)});
        var format=new WrapPanel();header.Children.Add(format);
        var fonts=new ComboBox{ItemsSource=LayoutRules.Fonts,SelectedItem=layout.FontFamily,MinWidth=160};var size=new ComboBox{ItemsSource=Enumerable.Range(10,15),SelectedItem=layout.FontSize,MinWidth=90};format.Children.Add(new TextBlock{Text="الخط",VerticalAlignment=VerticalAlignment.Center});format.Children.Add(fonts);format.Children.Add(new TextBlock{Text="الحجم",VerticalAlignment=VerticalAlignment.Center});format.Children.Add(size);
        fonts.SelectionChanged+=(_,_)=>Change(()=>layout.FontFamily=(string)fonts.SelectedItem);size.SelectionChanged+=(_,_)=>Change(()=>layout.FontSize=(int)size.SelectedItem);
        format.Children.Add(Button("معاينة التنسيق",()=>
        {
            try{new Window{Owner=this,Title="معاينة المستند المحفوظ",Width=900,Height=740,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=new FlowDocumentScrollViewer{Document=preview(),IsToolBarVisible=false}}.ShowDialog();}
            catch(Exception e){MessageBox.Show(this,e.Message,"تعذر فتح المعاينة");}
        }));
        editor.ColumnDefinitions.Add(new(){Width=new GridLength(245)});editor.ColumnDefinitions.Add(new());root.Children.Add(editor);
        var tools=new DockPanel{Margin=new(0,8,16,0)};editor.Children.Add(tools);var actions=new StackPanel();DockPanel.SetDock(actions,Dock.Bottom);tools.Children.Add(actions);
        actions.Children.Add(Button("إضافة نص",()=>Add(LayoutBlockKind.Text)));actions.Children.Add(Button("إضافة جدول",()=>Add(LayoutBlockKind.Table)));
        actions.Children.Add(Button("نقل إلى أعلى",()=>Move(-1)));actions.Children.Add(Button("نقل إلى أسفل",()=>Move(1)));
        actions.Children.Add(Button("حذف العنصر المحدد",()=>{if(blocks.SelectedItem is LayoutBlock block&&MessageBox.Show(this,"حذف هذا العنصر الإضافي من المستند؟","حذف عنصر",MessageBoxButton.YesNo)==MessageBoxResult.Yes)Change(()=>layout.Blocks.Remove(block),()=>Refresh(null));}));
        tools.Children.Add(blocks);Grid.SetColumn(detail,1);editor.Children.Add(detail);blocks.SelectionChanged+=(_,_)=>Render();
        Content=root;Refresh(layout.Blocks.FirstOrDefault());
        Closing+=(_,e)=>{if(failed&&MessageBox.Show(this,"آخر تعديل لم يُحفظ. ستبقى النسخة المحفوظة السابقة. إغلاق النافذة؟","تعديل غير محفوظ",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)e.Cancel=true;};
    }
    static Button Button(string title,Action action){var button=new Button{Content=title};button.Click+=(_,_)=>action();return button;}
    void Change(Action action,Action? after=null)
    {
        if(building||failed)return;
        try{action();LayoutRules.Validate(layout);persist(LayoutRules.Copy(layout));status.Text="تم حفظ التخصيص محلياً • "+DateTime.Now.ToString("HH:mm:ss");after?.Invoke();}
        catch(Exception e){failed=true;editor.IsEnabled=false;status.Text="لم يُحفظ آخر تعديل: "+e.Message;MessageBox.Show(this,status.Text,"تعذر حفظ التخصيص");}
    }
    void Refresh(LayoutBlock? selected){blocks.ItemsSource=null;blocks.ItemsSource=layout.Blocks;blocks.SelectedItem=selected??layout.Blocks.FirstOrDefault();Render();}
    void Add(LayoutBlockKind kind)
    {
        if(layout.Blocks.Count>=64){MessageBox.Show(this,"وصلت إلى الحد الأقصى للعناصر الإضافية.");return;}
        var block=new LayoutBlock{Kind=kind,Title=kind==LayoutBlockKind.Text?"نص إضافي":"جدول إضافي",Columns=kind==LayoutBlockKind.Table?["البيان","القيمة"]:[],Rows=kind==LayoutBlockKind.Table?[["",""]]:[]};
        Change(()=>layout.Blocks.Add(block),()=>Refresh(block));
    }
    void Move(int offset)
    {
        if(blocks.SelectedItem is not LayoutBlock block)return;var current=layout.Blocks.IndexOf(block);var next=current+offset;if(next<0||next>=layout.Blocks.Count)return;
        Change(()=>{layout.Blocks.RemoveAt(current);layout.Blocks.Insert(next,block);},()=>Refresh(block));
    }
    void Render()
    {
        building=true;
        try
        {
            if(blocks.SelectedItem is not LayoutBlock block){detail.Content=new TextBlock{Text="أضف نصاً أو جدولاً، ثم اختره لتعديل محتواه.",Margin=new(20)};return;}
            var panel=new StackPanel{Margin=new(8)};detail.Content=new ScrollViewer{Content=panel,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
            panel.Children.Add(new TextBlock{Text="عنوان العنصر"});var title=new TextBox{Text=block.Title,MaxLength=500};panel.Children.Add(title);title.TextChanged+=(_,_)=>Change(()=>block.Title=title.Text);
            var format=new WrapPanel();var bold=new CheckBox{Content="خط عريض",IsChecked=block.Bold,Margin=new(10)};format.Children.Add(bold);bold.Click+=(_,_)=>Change(()=>block.Bold=bold.IsChecked==true);
            var alignment=new ComboBox{ItemsSource=new[]{"يمين","وسط","يسار"},SelectedIndex=(int)block.Alignment,MinWidth=120};format.Children.Add(alignment);alignment.SelectionChanged+=(_,_)=>Change(()=>block.Alignment=(LayoutAlignment)alignment.SelectedIndex);panel.Children.Add(format);
            if(block.Kind==LayoutBlockKind.Text)
            {
                var text=new TextBox{Text=block.Text,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,MinHeight=250,MaxLength=64000,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};panel.Children.Add(text);text.TextChanged+=(_,_)=>Change(()=>block.Text=text.Text);return;
            }
            panel.Children.Add(new TextBlock{Text="عناوين الأعمدة — القيم نصية، دون حسابات تلقائية",Margin=new(0,10,0,8)});
            var headers=new WrapPanel();panel.Children.Add(headers);
            var grid=new DataGrid{AutoGenerateColumns=false,CanUserAddRows=false,CanUserDeleteRows=false,MinHeight=220,MaxHeight=400,ItemsSource=block.Rows.Select(row=>new LayoutRow(row,()=>Change(()=>{}))).ToList()};
            foreach(var index in Enumerable.Range(0,block.Columns.Count))
            {
                var column=new DataGridTextColumn{Header=block.Columns[index],Binding=new Binding($"[{index}]"){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged},Width=new DataGridLength(1,DataGridLengthUnitType.Star),MinWidth=90};grid.Columns.Add(column);
                var cell=new StackPanel{Width=145,Margin=new(4)};var caption=new TextBox{Text=block.Columns[index],MaxLength=500};cell.Children.Add(caption);caption.TextChanged+=(_,_)=>Change(()=>{block.Columns[index]=caption.Text;column.Header=caption.Text;});
                cell.Children.Add(Button("حذف العمود",()=>{if(block.Columns.Count==1){MessageBox.Show(this,"يجب أن يبقى عمود واحد على الأقل.");return;}if(MessageBox.Show(this,"حذف العمود وخلاياه من هذا الجدول؟","حذف عمود",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;Change(()=>{foreach(var row in block.Rows)row.RemoveAt(index);block.Columns.RemoveAt(index);},Render);}));headers.Children.Add(cell);
            }
            panel.Children.Add(grid);var rowActions=new WrapPanel();panel.Children.Add(rowActions);
            rowActions.Children.Add(Button("إضافة عمود",()=>{if(block.Columns.Count>=12){MessageBox.Show(this,"الحد الأقصى 12 عموداً للجدول.");return;}Change(()=>{block.Columns.Add("عمود جديد");foreach(var row in block.Rows)row.Add("");},Render);}));
            rowActions.Children.Add(Button("إضافة صف",()=>{if(block.Rows.Count>=2000){MessageBox.Show(this,"الحد الأقصى 2000 صف للجدول.");return;}Change(()=>block.Rows.Add(Enumerable.Repeat("",block.Columns.Count).ToList()),Render);}));
            rowActions.Children.Add(Button("حذف الصف المحدد",()=>{if(grid.SelectedItem is LayoutRow row)Change(()=>block.Rows.Remove(row.Values),Render);}));
        }
        finally{building=false;}
    }
    sealed class LayoutRow(List<string> values,Action changed)
    {
        public List<string> Values=>values;
        public string this[int index]{get=>values[index];set{if(values[index]==value)return;values[index]=value;changed();}}
    }
}
