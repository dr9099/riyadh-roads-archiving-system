using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;

namespace Riyadh.Archive.Desktop;

public partial class MainWindow : Window
{
    readonly ArchiveStore _store;
    readonly ServerConnection _connection;
    readonly HashSet<Guid> _uploaded=[];
    bool _syncing;
    bool _closed;
    int _ticks;
    Guid? _conflict;
    string? _personalConflict;
    List<CatalogItem> _catalog=[];
    readonly AccessPolicy _access;
    readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly string _dataRoot;
    readonly HashSet<string> _notified = [];
    ArchiveDocument? _current;
    UserPreferences _preferences;
    string _reason = "";
    bool _loading;
    Panel? _editor;
    TextBlock? _totals;
    public MainWindow(ServerConnection connection)
    {
        InitializeComponent();
        _connection=connection;
        var session=connection.Session??throw new UnauthorizedAccessException();
        _dataRoot = Path.Combine(ServerConnection.Root,session.User.Id.ToString("N"));
        Directory.CreateDirectory(_dataRoot);
        _access=connection.Policy();
        _store = new(Path.Combine(_dataRoot,"archive.db"),session.VaultKey,_access);
        _catalog=_store.ReadPersonal<List<CatalogItem>>("catalog",[]);
        _preferences = _store.ReadPersonal("preferences", new UserPreferences());
        _timer.Tick += Tick; _timer.Start();
        Closing += (_,_) => { _closed=true;_timer.Stop();_connection.ObserveClock();if(!_syncing)_store.Dispose(); };
        Loaded+=async(_,_)=>await Synchronize();
        ShowHome();
    }
    static TextBlock Text(string value, double size=15, bool bold=false) => new() { Text=value, FontSize=size, FontWeight=bold ? FontWeights.SemiBold : FontWeights.Normal, Margin=new(0,0,0,10) };
    static Border Card(UIElement child) => new() { Background=Brushes.White, CornerRadius=new(12), Padding=new(22), Margin=new(0,0,0,16), Child=child };
    static Button ActionButton(string caption, Action action, bool secondary=false)
    {
        var b = new Button { Content=caption };
        if (secondary) { b.Background=new SolidColorBrush(Color.FromRgb(234,241,247)); b.Foreground=new SolidColorBrush(Color.FromRgb(1,88,149)); }
        b.Click += (_,_) => action(); return b;
    }
    void Guard(Action action)
    {
        try { action(); }
        catch (Exception ex) { Status.Text="لم تكتمل العملية: " + ex.Message; MessageBox.Show(this,ex.Message,"تعذر إكمال العملية",MessageBoxButton.OK,MessageBoxImage.Warning); }
    }
    void Page(string title, UIElement content)
    {
        _current=null; _editor=null; PageTitle.Text=title;
        PageContent.Content = new ScrollViewer { Content=content, VerticalScrollBarVisibility=ScrollBarVisibility.Auto, HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled };
    }
    void Navigate(object sender, RoutedEventArgs e) => Guard(() =>
    {
        switch ((sender as Button)?.Tag as string)
        {
            case "home": ShowHome(); break;
            case "supplies": ShowKind(DocumentKind.Supplies); break;
            case "requests": ShowKind(DocumentKind.Requests); break;
            case "claims": ShowKind(DocumentKind.Claims); break;
            case "contracts": ShowKind(DocumentKind.Contracts); break;
            case "works": ShowWorks(); break;
            case "reports": ShowReports(); break;
            case "notes": ShowNotes(); break;
            case "backup": ShowBackup(); break;
            case "settings": ShowSettings(); break;
        }
    });
    void ShowHome()
    {
        var docs=_store.ListDocuments(); var root=new StackPanel();
        root.Children.Add(Text("أعمال منظمة. وصول أسرع.",32,true));
        root.Children.Add(Text("ابدأ مستنداً مستقلاً، أو تابع عملاً من آخر حفظ محلي.",16));
        var stats=new UniformGridEx(3);
        foreach (var entry in new[] { ("جميع الأعمال",docs.Count.ToString()), ("مسودات قابلة للاستكمال",docs.Count(d=>d.State==DocumentState.Draft).ToString()), ("المرفقات المحفوظة",docs.Sum(d=>d.Attachments.Count).ToString()) })
        { var p=new StackPanel(); p.Children.Add(Text(entry.Item2,32,true)); p.Children.Add(Text(entry.Item1,14)); var c=Card(p); c.Margin=new(0,8,12,16); stats.Children.Add(c); }
        root.Children.Add(stats);
        var types=new UniformGridEx(2);
        foreach (var kind in Enum.GetValues<DocumentKind>())
        { var p=new StackPanel(); p.Children.Add(Text(ArchiveRules.KindName(kind),22,true)); p.Children.Add(Text(kind==DocumentKind.Supplies ? "سندات التسليم والتوريد ومرفقاتها" : kind==DocumentKind.Requests ? "نماذج الاحتياجات الإدارية والمالية" : kind==DocumentKind.Claims ? "أرشفة تفصيلية وإعداد مستقل" : "أرشفة أساسية وتفصيلية وإعداد العقود",14)); p.Children.Add(ActionButton("فتح مساحة العمل",()=>ShowKind(kind))); var c=Card(p); c.Margin=new(0,0,12,16); types.Children.Add(c); }
        root.Children.Add(types); root.Children.Add(Text("آخر الأعمال",21,true));
        if(docs.Count==0) root.Children.Add(Card(Text("لا توجد أعمال بعد. اختر نوع المستند أعلاه لإنشاء أول مسودة.")));
        else root.Children.Add(DocumentGrid(docs.Take(6).ToList()));
        Page("الرئيسية",root); Status.Text="الحفظ المحلي جاهز • العمليات المنتظرة: "+_store.PendingCount();
    }
    void ShowKind(DocumentKind kind)
    {
        var root=new StackPanel(); root.Children.Add(Text(ArchiveRules.KindName(kind),27,true));
        root.Children.Add(Text("كل مستند يحتفظ ببياناته وتخصيصاته بصورة مستقلة.",15));
        var actions=new WrapPanel();
        var templates=_store.ReadPersonal<TemplateCatalog>("companyTemplates",TemplateRules.Defaults());
        foreach(var template in templates.Templates.Where(t=>t.Kind==kind))actions.Children.Add(ActionButton(template.Name,()=>Guard(()=>Create(kind,template.Variant,template))));
        root.Children.Add(actions);
        root.Children.Add(Text("القالب والحقول المطلوبة محفوظة داخل كل مستند؛ إعدادات الشركة تطبق على الأعمال الجديدة فقط.",13));
        root.Children.Add(DocumentGrid(_store.ListDocuments().Where(d=>d.Kind==kind).ToList()));
        Page(ArchiveRules.KindName(kind),root);
    }
    void Create(DocumentKind kind,string variant,DocumentTemplate template)
    {
        _access.RequireWrite();
        var d=new ArchiveDocument { UserId=_store.UserId, Kind=kind, Variant=variant, Calculation=_preferences.Calculation,
            Title=$"{ArchiveRules.KindName(kind)} — {DateTime.Now:yyyy-MM-dd HH:mm}" };
        var settings=_store.ReadPersonal<Dictionary<string,string>>("companySettings",[]);
        if(int.TryParse(settings.GetValueOrDefault("taxMode"),out var tax)&&Enum.IsDefined((TaxMode)tax))d.Tax=(TaxMode)tax;
        TemplateRules.Apply(d,template);
        if(kind==DocumentKind.Claims){var mode=settings.GetValueOrDefault("claimMode","2");var field=d.CustomFields.FirstOrDefault(f=>f.Label=="طريقة الكميات");if(field!=null)field.Value=mode=="0"?"كميات الفترة الحالية":mode=="1"?"الكميات التراكمية":"";}
        _store.Save(d); Open(d);
    }
    DataGrid DocumentGrid(List<ArchiveDocument> documents)
    {
        var grid=new DataGrid { ItemsSource=documents, IsReadOnly=true, CanUserAddRows=false, MinHeight=220, MaxHeight=460, Margin=new(0,18,0,0) };
        foreach(var (header,path,width) in new[] { ("اسم العمل","Title",2.0), ("المشروع","Project",1.0), ("المورد / الطرف","Supplier",1.0), ("رقم المستند","Number",0.8), ("تاريخ المستند","DocumentDate",1.0) })
        { var binding=new Binding(path); if(path=="DocumentDate") binding.StringFormat="yyyy-MM-dd"; grid.Columns.Add(new DataGridTextColumn { Header=header, Binding=binding, Width=new DataGridLength(width,DataGridLengthUnitType.Star) }); }
        grid.MouseDoubleClick += (_,_)=> { if(grid.SelectedItem is ArchiveDocument d) Guard(()=>Open(_store.Find(d.Id)!)); };
        var factory = new FrameworkElementFactory(typeof(Button)); factory.SetValue(Button.ContentProperty,"فتح"); factory.SetValue(Button.PaddingProperty,new Thickness(10,4,10,4));
        factory.AddHandler(Button.ClickEvent,new RoutedEventHandler((sender,_)=> { if((sender as FrameworkElement)?.DataContext is ArchiveDocument d) Guard(()=>Open(_store.Find(d.Id)!)); }));
        grid.Columns.Add(new DataGridTemplateColumn { Header="",CellTemplate=new DataTemplate { VisualTree=factory },Width=76 });
        return grid;
    }
    void Open(ArchiveDocument document)
    {
        _loading=true; _reason="";
        var root=new StackPanel();
        var tools=new WrapPanel();
        tools.Children.Add(ActionButton("حفظ العمل",()=>Guard(()=> { _access.RequireWrite(); _store.Save(document,true,_reason); Status.Text="تم حفظ العمل نهائياً • " + DateTime.Now.ToString("HH:mm:ss"); Open(document); })));
        tools.Children.Add(ActionButton("طباعة",()=>Guard(()=> { _access.RequireWrite(); DocumentOutput.Print(this,document); }),true));
        tools.Children.Add(ActionButton("تصدير PDF",()=>Guard(()=>{_access.RequireWrite();var dialog=new SaveFileDialog{Filter="PDF (*.pdf)|*.pdf",FileName="مستند.pdf"};if(dialog.ShowDialog(this)==true){DocumentOutput.Pdf(dialog.FileName,document);Status.Text="تم تصدير PDF";}}),true));
        tools.Children.Add(ActionButton("تصدير Excel",()=>Guard(()=>ExportDocument(document)),true));
        tools.Children.Add(ActionButton("سجل التعديلات",()=>Guard(()=>ShowHistory(document)),true));
        if(document.State==DocumentState.Saved) tools.Children.Add(ActionButton("تصحيح المستند",()=>
        {
            if(!_access.CanWrite) { Guard(_access.RequireWrite); return; }
            var reason=Prompt("سبب التعديل","اكتب سبب تصحيح المستند المحفوظ:");
            if(string.IsNullOrWhiteSpace(reason)) return;
            var previousState=document.State;
            try{_reason=reason;document.State=DocumentState.Draft;_store.Save(document,reason:_reason);Open(document);_reason=reason;}
            catch(Exception error){document.State=previousState;Status.Text="تعذر بدء التصحيح: "+error.Message;return;}
            if(_editor!=null) _editor.IsEnabled=true; Status.Text="مسودة تصحيح محفوظة • أكمل التعديل ثم احفظ نهائياً";
        },true));
        root.Children.Add(tools);
        root.Children.Add(Text($"إنشاء: {document.CreatedUtc.ToLocalTime():yyyy-MM-dd HH:mm}   •   الإصدار {document.Revision}   •   {(document.State==DocumentState.Draft?"مسودة":"محفوظ نهائياً")}   •   {(document.Calculation==CalculationMode.Manual?"إدخال يدوي":"حساب داخل النموذج")}",13));
        var editor=new StackPanel();
        var fields=new UniformGridEx(3);
        AddField(fields,"اسم العمل",document,nameof(document.Title)); AddField(fields,"رقم المستند",document,nameof(document.Number)); AddDate(fields,"تاريخ المستند الورقي",document,nameof(document.DocumentDate));
        AddCatalog(fields,"اسم المشروع",document,nameof(document.Project),"project");
        var networkChoice=AddCatalog(fields,"نوع الشبكة",document,nameof(document.Network),"network");
        var supplierChoice=AddCatalog(fields,"المورد / الطرف المعني",document,nameof(document.Supplier),"supplier");
        if(document.Kind==DocumentKind.Supplies)
        {
            void RefreshSuppliers(bool preserveExisting)
            {
                var network=_catalog.FirstOrDefault(x=>x.Kind=="network"&&x.Name==document.Network);
                var values=_catalog.Where(x=>x.Kind=="supplier"&&x.Active&&network!=null&&x.NetworkIds?.Contains(network.Id)==true).Select(x=>x.Name).Append("").ToList();
                var previous=document.Supplier;if(preserveExisting)values.Add(previous);
                supplierChoice.SetCurrentValue(ComboBox.ItemsSourceProperty,values.Distinct().Order().ToList());
                supplierChoice.SetCurrentValue(ComboBox.SelectedItemProperty,preserveExisting||values.Contains(previous)?previous:"");
                supplierChoice.ToolTip=network==null?"اختر الشبكة أولاً":"موردو الشبكة المختارة؛ القيمة القديمة محفوظة عند فتح مستند سابق";
            }
            RefreshSuppliers(true);networkChoice.SelectionChanged+=(_,_)=>{networkChoice.GetBindingExpression(ComboBox.SelectedItemProperty)?.UpdateSource();RefreshSuppliers(false);};
        }
        if(document.Kind==DocumentKind.Supplies)
        { AddField(fields,"الموقع",document,nameof(document.Location)); AddField(fields,"رقم التعميد — مرجع فقط",document,nameof(document.Authorization)); AddDate(fields,"تاريخ التعميد",document,nameof(document.AuthorizationDate)); }
        if(document.Kind==DocumentKind.Requests)
        {
            AddField(fields,"اسم صاحب الطلب",document,nameof(document.Person)); AddField(fields,"الجنسية",document,nameof(document.Nationality)); AddField(fields,"الوظيفة",document,nameof(document.Job));
            var p=new StackPanel { Margin=new(0,0,16,0) }; p.Children.Add(Text("نوع الطلب",13)); var combo=new ComboBox { ItemsSource=ArchiveRules.RequestTypes,IsEnabled=document.Template==null }; combo.SetBinding(ComboBox.SelectedItemProperty,new Binding(nameof(document.RequestType)) { Source=document,Mode=BindingMode.TwoWay }); p.Children.Add(combo); fields.Children.Add(p);
        }
        editor.Children.Add(Card(fields));
        var calculation=new WrapPanel();
        foreach(var pair in new[]{("إدخال يدوي",CalculationMode.Manual),("حساب داخل النموذج",CalculationMode.LocalArithmetic)})
        {var check=new CheckBox{Content=pair.Item1,IsChecked=document.Calculation==pair.Item2,Margin=new(10)};check.Click+=(_,_)=>{Guard(()=>{_access.RequireWrite();document.Calculation=pair.Item2;});foreach(CheckBox other in calculation.Children)other.IsChecked=other==check;};calculation.Children.Add(check);}editor.Children.Add(calculation);
        var taxOptions=new ComboBox{ItemsSource=new[]{"مبالغ شاملة الضريبة — جمع البنود","مبالغ قبل الضريبة — حساب بالنسبة المدخلة","إجمالي مدخل يدوياً — دون جمع تلقائي"},SelectedIndex=(int)document.Tax};taxOptions.SelectionChanged+=(_,_)=>document.Tax=(TaxMode)taxOptions.SelectedIndex;editor.Children.Add(taxOptions);AddField(editor,"نسبة الضريبة عند اختيار مبالغ قبل الضريبة — لا توجد نسبة مفترضة",document,nameof(document.TaxRate));
        var details=new StackPanel(); AddField(details,"الموضوع / البيان",document,nameof(document.Subject)); AddField(details,document.Kind==DocumentKind.Requests?"مبررات الطلب":"ملاحظات المستند",document,nameof(document.Justification),true);
        editor.Children.Add(Card(details));
        var rows=new StackPanel(); rows.Children.Add(Text("بنود المستند",20,true));
        var lineGrid=new DataGrid { ItemsSource=document.Lines,CanUserAddRows=false, MinHeight=210,MaxHeight=400 };
        foreach(var path in TemplateRules.DocumentColumns(document))
        {
            var caption=TemplateRules.Columns[path];
            if(path=="Unit" || path=="Item"&&document.Kind==DocumentKind.Supplies)
            {
                var kind=path=="Unit"?"unit":"item";var values=_catalog.Where(x=>x.Kind==kind&&x.Active).Select(x=>x.Name).Concat(document.Lines.Select(l=>path=="Unit"?l.Unit:l.Item)).Append("").Distinct().Order().ToList();
                lineGrid.Columns.Add(new DataGridComboBoxColumn{Header=caption,ItemsSource=values,SelectedItemBinding=new Binding(path){Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged},Width=new DataGridLength(path=="Item"?2:1,DataGridLengthUnitType.Star)});
            }
            else lineGrid.Columns.Add(new DataGridTextColumn { Header=caption,Binding=new Binding(path) { Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged,ValidatesOnExceptions=true },Width=new DataGridLength(path is "Item" or "Notes" ? 2:1,DataGridLengthUnitType.Star) });
        }
        rows.Children.Add(lineGrid);
        var rowActions=new WrapPanel(); rowActions.Children.Add(ActionButton("إضافة بند",()=>Guard(()=>{_access.RequireWrite();document.Lines.Add(new());}),true));
        rowActions.Children.Add(ActionButton("إزالة البند المحدد",()=>Guard(()=>{_access.RequireWrite();if(lineGrid.SelectedItem is LineItem line) document.Lines.Remove(line);}),true)); rows.Children.Add(rowActions);
        AddField(rows,"الإجمالي المدخل يدوياً — يُستخدم في وضع الإدخال اليدوي",document,nameof(document.ManualTotal));
        _totals=Text("",16,true); rows.Children.Add(_totals); editor.Children.Add(Card(rows));
        var extra=new StackPanel(); extra.Children.Add(Text("تخصيص هذا المستند",20,true)); extra.Children.Add(Text("حقول إضافية خاصة بهذا العمل؛ لا تغيّر القالب الافتراضي.",13));
        var customGrid=new DataGrid { ItemsSource=document.CustomFields,CanUserAddRows=false,MinHeight=120,MaxHeight=250 };
        customGrid.Columns.Add(new DataGridTextColumn {Header="اسم الحقل",Binding=new Binding("Label") { UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged },Width=new DataGridLength(1,DataGridLengthUnitType.Star)});
        customGrid.Columns.Add(new DataGridTextColumn {Header="القيمة",Binding=new Binding("Value") { UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged },Width=new DataGridLength(2,DataGridLengthUnitType.Star)});
        customGrid.BeginningEdit+=(_,e)=>{if(e.Column is DataGridBoundColumn column&&column.Binding is Binding binding&&binding.Path.Path=="Label"&&e.Row.Item is CustomField field&&document.Template?.Fields.Any(f=>f.Id==field.Id&&f.Required)==true)e.Cancel=true;};
        extra.Children.Add(customGrid); var extraActions=new WrapPanel(); extraActions.Children.Add(ActionButton("إضافة حقل",()=>Guard(()=>{_access.RequireWrite();document.CustomFields.Add(new());}),true));
        extraActions.Children.Add(ActionButton("إزالة الحقل المحدد",()=>Guard(()=>{_access.RequireWrite();if(customGrid.SelectedItem is CustomField field){if(document.Template?.Fields.Any(f=>f.Id==field.Id&&f.Required)==true)throw new InvalidOperationException("هذا حقل مطلوب في القالب ولا يمكن حذفه.");document.CustomFields.Remove(field);}}),true));extra.Children.Add(extraActions);
        extra.Children.Add(ActionButton("تنسيق النصوص والجداول الإضافية",()=>Guard(()=>
        {
            _access.RequireWrite();
            new LayoutEditorWindow(document.Layout,next=>
            {
                _access.RequireWrite();var previous=document.Layout;document.Layout=next;
                try{_store.Save(document,reason:_reason);}catch{document.Layout=previous;throw;}
            },()=>DocumentOutput.BuildDocument(document)){Owner=this}.ShowDialog();Open(document);
        }),true));
        AddField(extra,"نص إضافي يظهر في الطباعة",document,nameof(document.TemplateNotes),true);editor.Children.Add(Card(extra));
        root.Children.Add(editor);
        var attachments=new StackPanel();attachments.Children.Add(Text("المرفقات",20,true));
        var list=new ListBox { ItemsSource=document.Attachments,DisplayMemberPath="FileName",MinHeight=80,MaxHeight=200,BorderThickness=new(0),Margin=new(0,0,0,10) };attachments.Children.Add(list);
        var attachActions=new WrapPanel();
        attachActions.Children.Add(ActionButton("إرفاق PDF أو صور",()=>Guard(()=>ImportFiles(document)),true));
        attachActions.Children.Add(ActionButton("مسح عبر WIA",()=>Guard(()=>Scan(document)),true));
        attachActions.Children.Add(ActionButton("اختيار من مجلد الاستقبال",()=>Guard(()=>ImportFiles(document,true)),true));
        attachActions.Children.Add(ActionButton("معاينة المرفق",()=>Guard(()=>{if(list.SelectedItem is Attachment a) AttachmentPreview.Show(this,a,_store.ReadAttachment(document.Id,a));}),true));
        attachments.Children.Add(attachActions);root.Children.Add(Card(attachments));
        root.Children.Add(ActionButton("حفظ العمل",()=>Guard(()=>{_access.RequireWrite();_store.Save(document,true,_reason);Open(document);Status.Text="تم الحفظ النهائي بنجاح";})));
        Page(ArchiveRules.KindName(document.Kind)+" / "+document.Title,root);
        _current=document; _editor=editor; editor.IsEnabled=_access.CanWrite && document.State==DocumentState.Draft;
        Watch(document); _loading=false; UpdateTotals();
        Status.Text="تم استرجاع المستند من التخزين المحلي • التغييرات الصحيحة تُحفظ تلقائياً";
    }
    void AddField(Panel panel,string label,object source,string property,bool multiline=false)
    {
        var wrapper=new StackPanel { Margin=new(0,0,panel is UniformGridEx?16:0,0) }; wrapper.Children.Add(Text(label,13));
        var box=new TextBox { AcceptsReturn=multiline,TextWrapping=multiline?TextWrapping.Wrap:TextWrapping.NoWrap,MinHeight=multiline?90:38 };
        box.SetBinding(TextBox.TextProperty,new Binding(property) { Source=source,Mode=BindingMode.TwoWay,UpdateSourceTrigger=UpdateSourceTrigger.PropertyChanged,ValidatesOnExceptions=true });wrapper.Children.Add(box);panel.Children.Add(wrapper);
    }
    ComboBox AddCatalog(Panel panel,string label,ArchiveDocument source,string property,string kind)
    {
        var current=(string)typeof(ArchiveDocument).GetProperty(property)!.GetValue(source)!;
        var values=_catalog.Where(c=>c.Kind==kind&&c.Active).Select(c=>c.Name).Append(current).Distinct().Order().ToList();
        var wrapper=new StackPanel{Margin=new(0,0,16,0)};wrapper.Children.Add(Text(label,13));var box=new ComboBox{ItemsSource=values,IsEditable=false,ToolTip="قائمة الشركة التي يديرها الأدمن"};box.SetBinding(ComboBox.SelectedItemProperty,new Binding(property){Source=source,Mode=BindingMode.TwoWay});wrapper.Children.Add(box);panel.Children.Add(wrapper);return box;
    }
    static void AddDate(Panel panel,string label,object source,string property)
    {
        var wrapper=new StackPanel { Margin=new(0,0,16,0) }; wrapper.Children.Add(Text(label,13));
        var box=new DatePicker { SelectedDateFormat=DatePickerFormat.Short,Language=System.Windows.Markup.XmlLanguage.GetLanguage("en-CA") };
        box.SetBinding(DatePicker.SelectedDateProperty,new Binding(property) { Source=source,Mode=BindingMode.TwoWay }); wrapper.Children.Add(box);panel.Children.Add(wrapper);
    }
    readonly System.Runtime.CompilerServices.ConditionalWeakTable<ArchiveDocument,object> _watched=new();
    void Watch(ArchiveDocument d)
    {
        if(_watched.TryGetValue(d,out _)) return;
        _watched.Add(d,new());
        d.PropertyChanged += Changed;
        foreach(var l in d.Lines) l.PropertyChanged += Changed;
        foreach(var f in d.CustomFields) f.PropertyChanged += Changed;
        d.Lines.CollectionChanged += CollectionChanged; d.CustomFields.CollectionChanged += CollectionChanged;
    }
    void CollectionChanged(object? sender,NotifyCollectionChangedEventArgs e)
    {
        if(e.NewItems!=null) foreach(INotifyPropertyChanged item in e.NewItems) item.PropertyChanged += Changed;
        if(e.OldItems!=null) foreach(INotifyPropertyChanged item in e.OldItems) item.PropertyChanged -= Changed;
        Changed(sender,new(null));
    }
    void Changed(object? sender,PropertyChangedEventArgs e)
    {
        if(_loading || _current==null) return;
        try { _store.Save(_current,reason:_reason);UpdateTotals();Status.Text=$"محفوظ محلياً {DateTime.Now:HH:mm:ss} • الإصدار {_current.Revision} • في انتظار المزامنة"; }
        catch(Exception ex) { Status.Text="لم يتم الحفظ: "+ex.Message; if(_editor!=null) _editor.IsEnabled=false; }
    }
    void UpdateTotals()
    {
        if(_current==null||_totals==null)return;
        var c=ArchiveRules.Calculate(_current);
        _totals.Text=$"الإجمالي: {c.Total?.ToString("N2") ?? "—"}";
        if(c.Remaining.HasValue) _totals.Text+=$"    المتبقي: {c.Remaining:N2}    الفائض: {c.Surplus:N2}";
    }
    void ShowWorks()
    {
        var root=new StackPanel(); root.Children.Add(Text("اعثر على عملك واستكمله",24,true));
        var search=new TextBox { ToolTip="اسم العمل، المورد، الصنف، المشروع، الشبكة أو رقم المستند" };root.Children.Add(Text("بحث بالاسم أو الرقم أو الصنف أو المورد أو الشبكة",14));root.Children.Add(search);
        var documents=_store.ListDocuments();var grid=DocumentGrid(documents);root.Children.Add(grid);
        var resolve=new Button{Content="مراجعة تعارض المزامنة"};resolve.Click+=async(_,_)=>await ResolveConflict();root.Children.Add(resolve);
        search.TextChanged+=(_,_)=>grid.ItemsSource=documents.Where(d=>Matches(d,search.Text)).ToList();
        Page("الأعمال المحفوظة",root);
    }
    static string Normalize(string s)=>s.Trim().Normalize().Replace('أ','ا').Replace('إ','ا').Replace('آ','ا').Replace('ى','ي').Replace("ـ","").ToUpperInvariant();
    static bool Matches(ArchiveDocument d,string query)
    {
        var text=Normalize(string.Join(" ",new[]{d.Title,d.Number,d.Project,d.Network,d.Supplier,d.Subject,d.Location,string.Join(" ",d.Lines.Select(l=>l.Item))}));
        return Normalize(query).Split(' ',StringSplitOptions.RemoveEmptyEntries).All(text.Contains);
    }
    void ShowReports()
    {
        var root=new StackPanel();root.Children.Add(Text("تقارير أعمالي",25,true));
        root.Children.Add(ActionButton("تقارير الأصناف والموردين والشبكات والمشاريع",()=>new ReportsWindow(_store,_access){Owner=this}.ShowDialog(),true));
        root.Children.Add(Text("التصفية بتاريخ المستند الورقي. المستندات دون تاريخ لا تدخل في نطاق تاريخ محدد.",13));
        var filters=new WrapPanel();var kind=new ComboBox { ItemsSource=new[]{"جميع الأنواع","المشتريات","الطلبات","المستخلصات","العقود"},SelectedIndex=0,Width=170 };
        var from=new DatePicker{Width=160,ToolTip="من تاريخ"};var to=new DatePicker{Width=160,ToolTip="إلى تاريخ"};var query=new TextBox{Width=230,ToolTip="المورد أو الصنف أو المشروع"};
        filters.Children.Add(kind);filters.Children.Add(from);filters.Children.Add(to);filters.Children.Add(query);root.Children.Add(filters);
        var grid=DocumentGrid([]);var summary=Text("",15,true);List<ArchiveDocument> filtered=[];
        Action refresh=()=>
        {
            if(from.SelectedDate>to.SelectedDate)throw new InvalidOperationException("تاريخ البداية يجب ألا يكون بعد تاريخ النهاية.");
            filtered=_store.ListDocuments().Where(d=>(kind.SelectedIndex==0 || ArchiveRules.KindName(d.Kind)==kind.SelectedItem?.ToString()) && Matches(d,query.Text) && (!from.SelectedDate.HasValue || d.DocumentDate>=from.SelectedDate) && (!to.SelectedDate.HasValue || d.DocumentDate<=to.SelectedDate)).ToList();
            grid.ItemsSource=filtered;summary.Text=$"عدد المستندات: {filtered.Count}    •    المرفقات: {filtered.Sum(d=>d.Attachments.Count)}";
        };
        var actions=new WrapPanel();actions.Children.Add(ActionButton("عرض التقرير",()=>Guard(refresh)));
        actions.Children.Add(ActionButton("تصدير Excel",()=>Guard(()=>{_access.RequireWrite();refresh();var save=new SaveFileDialog{Filter="Excel (*.xlsx)|*.xlsx",FileName="تقرير الأعمال.xlsx"};if(save.ShowDialog(this)==true){DocumentOutput.WriteReport(save.FileName,filtered);Status.Text="تم تصدير التقرير";}}),true));
        actions.Children.Add(ActionButton("طباعة",()=>Guard(()=>{_access.RequireWrite();refresh();DocumentOutput.PrintReport(this,filtered);}),true));
        actions.Children.Add(ActionButton("تصدير PDF",()=>Guard(()=>{_access.RequireWrite();refresh();var dialog=new SaveFileDialog{Filter="PDF (*.pdf)|*.pdf",FileName="تقرير.pdf"};if(dialog.ShowDialog(this)==true)DocumentOutput.PdfReport(dialog.FileName,filtered);}),true));root.Children.Add(actions);root.Children.Add(summary);root.Children.Add(grid);refresh();Page("التقارير",root);
    }
    void ShowSettings()
    {
        var root=new StackPanel();root.Children.Add(Text("طريقة العمل الافتراضية",25,true));root.Children.Add(Text("تُطبّق على الأعمال الجديدة فقط؛ المستندات السابقة تحتفظ بإعداداتها.",15));
        root.Children.Add(ActionButton("بيانات حسابي وكلمة المرور",()=>new ProfileWindow(_connection){Owner=this}.ShowDialog(),true));
        var avatar=_store.ReadPersonal<byte[]>("avatar",[]);if(avatar.Length>0){using var stream=new MemoryStream(avatar);var picture=new System.Windows.Media.Imaging.BitmapImage();picture.BeginInit();picture.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;picture.StreamSource=stream;picture.EndInit();root.Children.Add(new Image{Source=picture,Width=90,Height=90,HorizontalAlignment=HorizontalAlignment.Right});}
        root.Children.Add(ActionButton("اختيار صورة شخصية",()=>Guard(()=>
        {
            _access.RequireWrite();var file=new OpenFileDialog{Filter="صور|*.png;*.jpg;*.jpeg"};if(file.ShowDialog(this)!=true)return;if(new FileInfo(file.FileName).Length>8*1024*1024)throw new InvalidOperationException("اختر صورة أصغر من 8 ميجابايت.");
            using var stream=File.OpenRead(file.FileName);var decoder=System.Windows.Media.Imaging.BitmapDecoder.Create(stream,System.Windows.Media.Imaging.BitmapCreateOptions.DelayCreation,System.Windows.Media.Imaging.BitmapCacheOption.None);var frame=decoder.Frames[0];if(frame.PixelWidth>60000||frame.PixelHeight>60000)throw new InvalidDataException("أبعاد الصورة غير مدعومة.");var portrait=frame.PixelHeight>frame.PixelWidth;stream.Position=0;var picture=new System.Windows.Media.Imaging.BitmapImage();picture.BeginInit();if(portrait)picture.DecodePixelHeight=256;else picture.DecodePixelWidth=256;picture.CacheOption=System.Windows.Media.Imaging.BitmapCacheOption.OnLoad;picture.StreamSource=stream;picture.EndInit();var encoder=new System.Windows.Media.Imaging.PngBitmapEncoder();encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(picture));using var encoded=new MemoryStream();encoder.Save(encoded);_store.WritePersonal("avatar",encoded.ToArray());ShowSettings();
        }),true));
        var manual=new CheckBox{Content="إدخال يدوي كامل",IsChecked=_preferences.Calculation==CalculationMode.Manual,Margin=new(0,14,0,14)};
        var arithmetic=new CheckBox{Content="حسابات بسيطة داخل النموذج",IsChecked=_preferences.Calculation==CalculationMode.LocalArithmetic,Margin=new(0,4,0,18)};
        bool changing=false;void Select(bool chooseManual){if(changing)return;changing=true;manual.IsChecked=chooseManual;arithmetic.IsChecked=!chooseManual;changing=false;}
        manual.Click+=(_,_)=>Select(true);arithmetic.Click+=(_,_)=>Select(false);root.Children.Add(manual);root.Children.Add(arithmetic);
        root.Children.Add(Text("الحسابات الحالية: جمع المبالغ المدخلة وحساب الفرق بين المطلوب والمستلم فقط. لا يوجد اشتقاق من مستندات أخرى.",14));
        root.Children.Add(Text("مجلد استقبال ملفات السكنر",18,true));var inbox=new TextBox{Text=_preferences.InboxFolder};root.Children.Add(inbox);
        root.Children.Add(ActionButton("اختيار المجلد",()=>{var dialog=new OpenFolderDialog();if(dialog.ShowDialog(this)==true)inbox.Text=dialog.FolderName;},true));
        var sounds=new CheckBox{Content="صوت تنبيه عند موعد التذكير",IsChecked=_preferences.Sounds,Margin=new(0,16,0,18)};root.Children.Add(sounds);
        root.Children.Add(ActionButton("حفظ إعداداتي",()=>Guard(()=>{_preferences=new(manual.IsChecked==true?CalculationMode.Manual:CalculationMode.LocalArithmetic,sounds.IsChecked==true,inbox.Text.Trim());_store.WritePersonal("preferences",_preferences);Status.Text="تم حفظ الإعدادات للأعمال الجديدة";})));
        root.Children.Add(Text("OCR مؤجل وغير مفعّل. قوائم الشركة والإعدادات الأساسية يديرها الأدمن وتُحدّث عند الاتصال.",13));Page("الإعداد والتهيئة",Card(root));
    }
    void ShowNotes()
    {
        var root=new StackPanel();var notes=_store.ReadPersonal<List<PersonalNote>>("notes",[]);var list=new ListBox{ItemsSource=notes.OrderByDescending(n=>n.UpdatedUtc),DisplayMemberPath="Title",MinHeight=130,MaxHeight=250};
        root.Children.Add(Text("ملاحظاتي وتذكيراتي",24,true));root.Children.Add(list);var title=new TextBox();var body=new TextBox{AcceptsReturn=true,MinHeight=120,TextWrapping=TextWrapping.Wrap};var date=new DatePicker();var time=new TextBox{Text="09:00",FlowDirection=FlowDirection.LeftToRight};
        root.Children.Add(Text("العنوان",14));root.Children.Add(title);root.Children.Add(Text("الملاحظة",14));root.Children.Add(body);root.Children.Add(Text("موعد اختياري للتذكير — يعمل أثناء فتح التطبيق",14));root.Children.Add(date);root.Children.Add(time);
        var repetitions=new ComboBox{ItemsSource=Enumerable.Range(1,24),SelectedItem=1};root.Children.Add(Text("عدد التنبيهات في اليوم المحدد — توزع من الموعد حتى نهاية اليوم",14));root.Children.Add(repetitions);
        Guid? selected=null;list.SelectionChanged+=(_,_)=>{if(list.SelectedItem is PersonalNote n){selected=n.Id;title.Text=n.Title;body.Text=n.Text;date.SelectedDate=n.ReminderUtc?.LocalDateTime.Date;time.Text=n.ReminderUtc?.LocalDateTime.ToString("HH:mm")??"09:00";repetitions.SelectedItem=n.DailyRepeatCount;}};
        var actions=new WrapPanel();actions.Children.Add(ActionButton("حفظ الملاحظة",()=>Guard(()=>
        {
            if(string.IsNullOrWhiteSpace(title.Text))throw new InvalidOperationException("أدخل عنوان الملاحظة.");DateTimeOffset? reminder=null;
            if(date.SelectedDate is DateTime day){if(!TimeSpan.TryParseExact(time.Text,"hh\\:mm",CultureInfo.InvariantCulture,out var hour)||hour.TotalHours>=24)throw new InvalidOperationException("اكتب الوقت بصيغة HH:mm.");reminder=new DateTimeOffset(day+hour);}
            var id=selected??Guid.NewGuid();notes.RemoveAll(n=>n.Id==id);notes.Add(new(id,title.Text,body.Text,DateTimeOffset.UtcNow,reminder,(int)(repetitions.SelectedItem??1)));_store.WritePersonal("notes",notes);ShowNotes();Status.Text="تم حفظ الملاحظة";
        })));
        actions.Children.Add(ActionButton("ملاحظة جديدة",()=>{selected=null;title.Clear();body.Clear();date.SelectedDate=null;},true));
        actions.Children.Add(ActionButton("حذف المحددة",()=>Guard(()=>{if(selected is Guid id && MessageBox.Show(this,"حذف الملاحظة المحددة؟","تأكيد",MessageBoxButton.YesNo)==MessageBoxResult.Yes){notes.RemoveAll(n=>n.Id==id);_store.WritePersonal("notes",notes);ShowNotes();}}),true));root.Children.Add(actions);Page("ملاحظاتي وتذكيراتي",Card(root));
    }
    void ShowBackup()
    {
        var root=new StackPanel();root.Children.Add(Text("نسخة محلية محمية",25,true));root.Children.Add(Text("تضم أعمال الحساب ومرفقاته وتخصيصاته وملاحظاته وتذكيراته وإعداداته. احتفظ بعبارة الحماية؛ لن تتمكن من فتح النسخة بدونها.",15));
        root.Children.Add(ActionButton("النسخ والاستعادة عبر Google Drive",()=>Guard(()=>{_access.RequireWrite();if(_syncing)throw new InvalidOperationException("انتظر اكتمال محاولة المزامنة ثم أعد المحاولة.");_timer.Stop();try{new CloudBackupWindow(_connection,_store){Owner=this}.ShowDialog();}finally{_timer.Start();}}),true));
        root.Children.Add(Text("عبارة حماية النسخة — 12 حرفاً على الأقل",14));var password=new PasswordBox();root.Children.Add(password);
        root.Children.Add(ActionButton("إنشاء نسخة احتياطية",()=>Guard(()=>{_access.RequireWrite();var safeName=string.Concat(_connection.Session!.User.Name.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));var dialog=new SaveFileDialog{Filter="نسخة أرشيف محمية (*.rrbackup)|*.rrbackup",FileName=$"{safeName}_{DateTime.Now:yyyy-MM-dd_HH-mm}.rrbackup"};if(dialog.ShowDialog(this)==true){BackupArchive.Write(dialog.FileName,_store,password.Password);Status.Text="تم إنشاء النسخة المحمية بنجاح";password.Clear();}})));
        root.Children.Add(ActionButton("معاينة نسخة للاستعادة",()=>Guard(()=>
        {
            _access.RequireWrite();var dialog=new OpenFileDialog{Filter="نسخة أرشيف محمية (*.rrbackup)|*.rrbackup"};if(dialog.ShowDialog(this)!=true)return;
            if(_syncing)throw new InvalidOperationException("انتظر انتهاء المزامنة ثم أعد المحاولة.");
            using var backup=new BackupArchive(dialog.FileName,password.Password);_timer.Stop();
            try{new RestoreWindow(_store,backup.Manifest,backup.Attachment,backup.History){Owner=this}.ShowDialog();_preferences=_store.ReadPersonal("preferences",new UserPreferences());}finally{_timer.Start();}
        }),true));
        root.Children.Add(Text("المعاينة تتيح اختيار كل عمل وملاحظة. لا تُستبدل التعارضات إلا باختيارك الصريح.",13));Page("النسخ والاستعادة",Card(root));
    }
    void ShowHistory(ArchiveDocument d)
    {
        new HistoryWindow(_store,d,_connection.Session!.User.Name){Owner=this}.ShowDialog();
    }
    void ImportFiles(ArchiveDocument d,bool inbox=false)
    {
        _access.RequireWrite();if(d.State==DocumentState.Saved&&string.IsNullOrWhiteSpace(_reason))throw new InvalidOperationException("اختر تصحيح المستند وأدخل السبب أولاً.");
        var dialog=new OpenFileDialog{Filter="مرفقات السند|*.pdf;*.png;*.jpg;*.jpeg;*.tif;*.tiff",Multiselect=true};
        if(inbox){if(!Directory.Exists(_preferences.InboxFolder))throw new InvalidOperationException("اختر مجلد الاستقبال من الإعدادات أولاً.");dialog.InitialDirectory=_preferences.InboxFolder;}
        if(dialog.ShowDialog(this)!=true)return;
        foreach(var file in dialog.FileNames)
        {
            if(new FileInfo(file).Length>64*1024*1024)throw new InvalidOperationException("حد المرفق 64 ميجابايت. قسّم الملف الكبير قبل الاستيراد.");
            var bytes=File.ReadAllBytes(file);
            if(!AttachmentPreview.Confirm(this,Path.GetFileName(file),bytes))continue;
            _store.Import(d,file,_reason);
        }
        Status.Text="تم حفظ المرفقات المختارة وربطها بالسند";
    }
    void Scan(ArchiveDocument d)
    {
        _access.RequireWrite();if(d.State==DocumentState.Saved&&string.IsNullOrWhiteSpace(_reason))throw new InvalidOperationException("اختر تصحيح المستند أولاً.");
        new ScanWindow(_store,d,_reason,_access.RequireWrite){Owner=this}.ShowDialog();
        Status.Text="أُغلقت نافذة المسح. الصفحات التي أكدت إرفاقها محفوظة بالسند.";
    }
    void ExportDocument(ArchiveDocument d)
    {
        _access.RequireWrite();var dialog=new SaveFileDialog{Filter="Excel (*.xlsx)|*.xlsx",FileName="مستند.xlsx"};
        if(dialog.ShowDialog(this)==true){DocumentOutput.WriteDocument(dialog.FileName,d);Status.Text="تم تصدير ملف Excel";}
    }
    string? Prompt(string caption,string label)
    {
        var input=new TextBox { MinWidth=400 };string? result=null;var panel=new StackPanel{Margin=new(24)};panel.Children.Add(Text(label));panel.Children.Add(input);
        var window=new Window{Owner=this,Title=caption,Width=520,Height=240,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=panel};
        panel.Children.Add(ActionButton("متابعة",()=>{if(!string.IsNullOrWhiteSpace(input.Text)){result=input.Text.Trim();window.Close();}}));window.ShowDialog();return result;
    }
    async void Tick(object? sender,EventArgs e)
    {
        if(!_access.CanWrite){SessionBanner.Text="انتهت مهلة العمل دون اتصال • عرض فقط حتى التحقق من الحساب";if(_editor!=null)_editor.IsEnabled=false;}
        if(++_ticks%5==0)await Synchronize();
        if(_closed)return;
        foreach(var note in _store.ReadPersonal<List<PersonalNote>>("notes",[]).Where(n=>n.ReminderUtc.HasValue))
        {
            var start=note.ReminderUtc!.Value;var end=new DateTimeOffset(start.LocalDateTime.Date.AddDays(1));int count=Math.Clamp(note.DailyRepeatCount,1,24);
            for(int occurrence=0;occurrence<count;occurrence++)
            {
                var at=start+(end-start)*(occurrence/(double)count);if(at>DateTimeOffset.UtcNow||at<DateTimeOffset.UtcNow.AddMinutes(-1)||!_notified.Add(note.Id+"/"+note.UpdatedUtc.Ticks+"/"+occurrence))continue;
                Status.Text="تذكير: "+note.Title+" — "+note.Text;if(_preferences.Sounds)System.Media.SystemSounds.Asterisk.Play();
                ShowReminder(note);
            }
        }
    }
    void ShowReminder(PersonalNote note)
    {
        var panel=new StackPanel{Margin=new(18)};panel.Children.Add(Text(note.Title,19,true));panel.Children.Add(Text(note.Text,14));
        var popup=new Window{Title="تذكير",Width=360,Height=200,WindowStyle=WindowStyle.ToolWindow,ResizeMode=ResizeMode.NoResize,ShowInTaskbar=false,Topmost=true,ShowActivated=false,Content=panel,Left=SystemParameters.WorkArea.Left+18,Top=SystemParameters.WorkArea.Bottom-220};
        panel.Children.Add(ActionButton("إغلاق",popup.Close));var timer=new DispatcherTimer{Interval=TimeSpan.FromSeconds(20)};timer.Tick+=(_,_)=>{timer.Stop();popup.Close();};popup.Closed+=(_,_)=>timer.Stop();popup.Show();timer.Start();
    }
    async void Logout_Click(object sender,RoutedEventArgs e)
    {
        if(_syncing){Status.Text="انتظر اكتمال محاولة المزامنة ثم أعد تسجيل الخروج.";return;}
        _timer.Stop();try{await _connection.Logout();}catch(Exception){/* Local session is cleared even when offline. */}
        var welcome=new WelcomeWindow();Application.Current.MainWindow=welcome;welcome.Show();Close();
    }
    async void Chat_Click(object sender,RoutedEventArgs e)
    {
        try
        {
            var contacts=await _connection.Send<List<ChatContact>>(System.Net.Http.HttpMethod.Get,"api/chat/contacts");
            var panel=new StackPanel{Margin=new(20)};var window=new Window{Owner=this,Title="اختر المدير",Width=420,Height=360,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=panel};
            foreach(var contact in contacts)panel.Children.Add(ActionButton(contact.Name,()=>{window.Close();new ChatWindow(_connection,contact.Id,contact.Name){Owner=this}.Show();}));
            if(contacts.Count==0)panel.Children.Add(Text("لا يوجد مدير متاح للدردشة حالياً."));window.ShowDialog();
        }
        catch(Exception ex){Status.Text=ex is ServerException?ex.Message:"تعذر فتح الدردشة. تحقق من الاتصال.";}
    }
    async Task Synchronize()
    {
        if(_syncing||_closed)return;_syncing=true;
        try
        {
            _access.Renew(await _connection.Renew());if(_closed)return;
            if(_editor!=null&&_current!=null)_editor.IsEnabled=_current.State==DocumentState.Draft||!string.IsNullOrWhiteSpace(_reason);
            SessionBanner.Text="متصل • "+_connection.Session!.User.Name+" • تصريح العمل محدّث";
            if(_ticks%60==0||_catalog.Count==0){_catalog=await _connection.Send<List<CatalogItem>>(System.Net.Http.HttpMethod.Get,"api/catalog");if(_closed)return;_store.WritePersonal("catalog",_catalog);}
            if(_ticks%60==0){var settings=await _connection.Send<Dictionary<string,string>>(System.Net.Http.HttpMethod.Get,"api/settings");if(_closed)return;_store.WritePersonal("companySettings",settings);var templates=await _connection.Send<TemplateCatalog>(System.Net.Http.HttpMethod.Get,"api/templates");if(_closed)return;_store.WritePersonal("companyTemplates",templates);}
            for(int i=0;i<20;i++)
            {
                var upload=_store.NextUpload();if(upload==null)break;
                foreach(var a in upload.Document.Attachments)if(!_uploaded.Contains(a.Id)){await _connection.Upload(a.Id,_store.AttachmentEnvelope(a.Id));_uploaded.Add(a.Id);if(_closed)return;}
                var d=upload.Document;
                var names=new[]{d.Project,d.Network,d.Supplier}.Concat(d.Lines.SelectMany(l=>new[]{l.Item,l.Unit})).ToHashSet();
                SyncResult result;
                try{result=await _connection.Send<SyncResult>(System.Net.Http.HttpMethod.Put,"api/sync/document",new SyncPut(upload.Operation,d.Id,upload.ServerRevision,d.Revision,upload.EncryptedPayload,MetadataProjection.From(d),_catalog.Where(x=>names.Contains(x.Name)).Select(x=>x.Id).ToArray(),d.SchemaVersion,3));}
                catch(ServerException ex)when(ex.Status==System.Net.HttpStatusCode.Conflict){_conflict=d.Id;throw;}
                if(_closed)return;_store.Acknowledge(upload.Operation,result);
            }
            bool moreDocumentChanges=false;
            if(_store.PendingCount()==0)
            {
                // Bounded incremental pages leave time for history and personal synchronization.
                for(int pageNumber=0;pageNumber<3;pageNumber++)
                {
                    var page=await _connection.Send<DocumentChangesPage>(System.Net.Http.HttpMethod.Get,"api/sync/changes?after="+_store.DocumentCursor());if(_closed)return;
                    foreach(var change in page.Changes)
                    {
                        var remote=change.Document;
                        if(_store.ServerRevision(remote.DocumentId)<remote.ServerRevision)
                        {
                            var d=_store.DecodeRemote(remote);
                            foreach(var a in d.Attachments)
                            {
                                if(_store.HasVerifiedAttachment(d.Id,a))continue;
                                var encrypted=await _connection.Download(a.Id);if(_closed)return;_store.CacheRemoteAttachment(d.Id,a,encrypted);
                            }
                        }
                        try{_store.ApplyChange(change);}catch(InvalidOperationException){_conflict=remote.DocumentId;throw;}
                    }
                    moreDocumentChanges=page.HasMore;if(!page.HasMore)break;
                }
            }
            Status.Text=_store.PendingCount()==0&&!moreDocumentChanges?"تمت مزامنة الأعمال مع السيرفر":"محفوظ محلياً • جارٍ استكمال المزامنة";
            var history=_store.PendingHistory();
            if(history.Count>0){await _connection.Send<object>(System.Net.Http.HttpMethod.Put,"api/history",history);if(_closed)return;_store.AcknowledgeHistory(history);}
            var historyRows=await _connection.Send<List<RemoteHistory>>(System.Net.Http.HttpMethod.Get,"api/history?after="+_store.HistoryCursor());if(_closed)return;
            _store.ApplyHistory(historyRows);
            for(int i=0;i<3;i++)
            {
                var personal=_store.NextPersonalUpload();if(personal==null)break;
                try{var result=await _connection.Send<PersonalResult>(System.Net.Http.HttpMethod.Put,"api/personal",personal);if(_closed)return;_store.AcknowledgePersonal(personal.OperationId,result);}
                catch(ServerException ex)when(ex.Status==System.Net.HttpStatusCode.Conflict){_personalConflict=personal.Name;throw;}
            }
            if(_ticks%60==0)
            {
                var personalRows=await _connection.Send<List<RemotePersonal>>(System.Net.Http.HttpMethod.Get,"api/personal");if(_closed)return;
                foreach(var remote in personalRows)if(!_store.PersonalPending(remote.Name)&&_store.PersonalServerRevision(remote.Name)<remote.ServerRevision)_store.ApplyPersonal(remote);
                _preferences=_store.ReadPersonal("preferences",new UserPreferences());
            }
        }
        catch(ServerException ex)
        {
            if(ex.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                _access.Renew(_access.Lease with{ExpiresUtc=DateTimeOffset.MinValue});if(_editor!=null)_editor.IsEnabled=false;
                _connection.ClearSession();var welcome=new WelcomeWindow();Application.Current.MainWindow=welcome;welcome.Show();Close();return;
            }
            SessionBanner.Text=ex.Message;
        }
        catch(Exception){SessionBanner.Text=_access.CanWrite?"العمل محلياً • سنعيد محاولة الاتصال تلقائياً":"عرض فقط • تعذر التحقق من الحساب";}
        finally{_syncing=false;if(_closed)_store.Dispose();}
    }
    async Task ResolveConflict()
    {
        if(_syncing){Status.Text="انتظر اكتمال محاولة المزامنة ثم أعد المحاولة.";return;}
        if(_personalConflict!=null){await ResolvePersonalConflict();return;}
        if(_conflict is not Guid id){Status.Text="لا يوجد تعارض مسجّل. أعد محاولة المزامنة عند الاتصال.";return;}
        _syncing=true;
        try
        {
            _access.Renew(await _connection.Renew());var remote=await _connection.Send<RemoteDocument>(System.Net.Http.HttpMethod.Get,"api/sync/documents/"+id);if(_closed)return;
            var local=_store.Find(id)!;var server=_store.DecodeRemote(remote);
            var decision=MessageBox.Show(this,$"المحلي: {local.Title}\nآخر تعديل: {local.UpdatedUtc.ToLocalTime()}\nالسيرفر: {server.Title}\nآخر تعديل: {server.UpdatedUtc.ToLocalTime()}\n\nنعم: اعتماد المحلي للرفع مع الاحتفاظ بتاريخ السيرفر.\nلا: اعتماد السيرفر مع حفظ المحلي في سجل التعديلات.\nإلغاء: ترك النسختين دون تغيير.","حسم تعارض — اختر النسخة المعتمدة",MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
            if(decision==MessageBoxResult.Cancel)return;var reason=Prompt("حسم التعارض","سبب اعتماد النسخة المختارة:");if(string.IsNullOrWhiteSpace(reason))return;
            if(decision==MessageBoxResult.Yes)_store.RebaseLocal(id,remote.ServerRevision,reason);
            else{foreach(var a in server.Attachments){if(_store.HasVerifiedAttachment(server.Id,a))continue;var encrypted=await _connection.Download(a.Id);if(_closed)return;_store.CacheRemoteAttachment(server.Id,a,encrypted);}_store.ApplyRemote(remote,[],reason);}
            _conflict=null;ShowWorks();Status.Text="تم توثيق قرار حسم التعارض. ستتابع المزامنة تلقائياً.";
        }
        catch(Exception ex){Status.Text=ex is ServerException?ex.Message:"تعذر حسم التعارض؛ بقيت بياناتك محفوظة.";}
        finally{_syncing=false;if(_closed)_store.Dispose();}
    }
    async Task ResolvePersonalConflict()
    {
        if(_syncing||_personalConflict==null)return;_syncing=true;
        try
        {
            _access.Renew(await _connection.Renew());var rows=await _connection.Send<List<RemotePersonal>>(System.Net.Http.HttpMethod.Get,"api/personal");if(_closed)return;
            var remote=rows.Single(x=>x.Name==_personalConflict);var label=remote.Name=="notes"?"الملاحظات والتذكيرات":remote.Name=="avatar"?"الصورة الشخصية":"الإعدادات الشخصية";
            var local=_store.ReadPersonal<System.Text.Json.JsonElement>(remote.Name,default);var server=_store.DecodePersonal<System.Text.Json.JsonElement>(remote);
            var panel=new StackPanel{Margin=new(20)};panel.Children.Add(Text("مقارنة "+label,21,true));
            panel.Children.Add(Text("المحلي",16,true));panel.Children.Add(new TextBox{Text=remote.Name=="avatar"?"صورة محلية":System.Text.Json.JsonSerializer.Serialize(local,new System.Text.Json.JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}),IsReadOnly=true,MaxHeight=160,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,TextWrapping=TextWrapping.Wrap});
            panel.Children.Add(Text("السيرفر",16,true));panel.Children.Add(new TextBox{Text=remote.Name=="avatar"?"صورة محفوظة على السيرفر":System.Text.Json.JsonSerializer.Serialize(server,new System.Text.Json.JsonSerializerOptions{WriteIndented=true,Encoder=System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping}),IsReadOnly=true,MaxHeight=160,VerticalScrollBarVisibility=ScrollBarVisibility.Auto,TextWrapping=TextWrapping.Wrap});
            var reason=new TextBox();panel.Children.Add(Text("سبب اعتماد النسخة",14));panel.Children.Add(reason);var window=new Window{Owner=this,Title="حسم تعارض البيانات الشخصية",Width=780,Height=690,Content=new ScrollViewer{Content=panel},WindowStartupLocation=WindowStartupLocation.CenterOwner};
            panel.Children.Add(ActionButton("اعتماد المحلي",()=>Guard(()=>{_store.RebasePersonal(remote,reason.Text);_personalConflict=null;window.Close();})));panel.Children.Add(ActionButton("اعتماد السيرفر",()=>Guard(()=>{_store.ApplyPersonal(remote,true,reason.Text);_personalConflict=null;window.Close();})));panel.Children.Add(ActionButton("إلغاء",window.Close,true));window.ShowDialog();_preferences=_store.ReadPersonal("preferences",new UserPreferences());
        }
        catch(Exception ex){Status.Text=ex is ServerException?ex.Message:"تعذر حسم تعارض البيانات الشخصية؛ بقيت النسختان محفوظتين.";}
        finally{_syncing=false;if(_closed)_store.Dispose();}
    }
}

sealed record ChatContact(Guid Id,string Name);

sealed class UniformGridEx : System.Windows.Controls.Primitives.UniformGrid
{
    public UniformGridEx(int columns) { Columns=columns; }
}
