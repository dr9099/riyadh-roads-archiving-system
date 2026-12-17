using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Desktop;

public sealed record EmployeeRow(Guid Id,string Name,string Phone,string Email,string Job,string Department,int Role,int Approval,bool Disabled,string? Note,DateTime? LastSeen,string? LastAction,DateTime? LastActionAt);
public sealed record ActivityRow(long Id,Guid Actor,string Name,string Action,Guid? Target,DateTime At);
public sealed record InvitationRow(Guid Id,string Phone,string Email,DateTimeOffset ExpiresUtc,bool Revoked,bool Redeemed);
public sealed record IssuedInvitation(Guid Id,string Code,string Phone,string Email,DateTimeOffset ExpiresUtc);


public sealed class AdminWindow : Window
{
    readonly ServerConnection connection;
    readonly ContentControl content=new();
    readonly TextBlock status=new(){Text="جارٍ الاتصال…",Margin=new(16)};
    public AdminWindow(ServerConnection connection)
    {
        this.connection=connection;Title="طرق الرياض • إدارة الأرشيف";Width=1400;Height=900;MinWidth=1050;MinHeight=700;WindowStartupLocation=WindowStartupLocation.CenterScreen;
        var layout=new DockPanel{Margin=new(24)};var menu=new WrapPanel();DockPanel.SetDock(menu,Dock.Top);layout.Children.Add(menu);DockPanel.SetDock(status,Dock.Bottom);layout.Children.Add(status);layout.Children.Add(content);Content=layout;
        foreach(var item in new (string,Func<Task>)[]{("لوحة المتابعة",Dashboard),("طلبات الحسابات",()=>Users(true)),("الموظفون",()=>Users(false)),("سجل العمليات",Activity),("القوائم والثوابت",Catalog),("إعدادات الشركة",Settings),("تسجيل الخروج",Logout)})menu.Children.Add(Button(item.Item1,item.Item2));
        menu.Children.Insert(1,Button("دعوات الموظفين",Invitations));
        Loaded+=async(_,_)=>await Run(Dashboard);
    }
    Button Button(string text,Func<Task> action){var b=new Button{Content=text};b.Click+=async(_,_)=>{b.IsEnabled=false;try{await Run(action);}finally{b.IsEnabled=true;}};return b;}
    async Task Run(Func<Task> action){try{await action();status.Text="تم تحديث البيانات";}catch(ServerException e)when(e.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden){connection.ClearSession();var welcome=new WelcomeWindow();Application.Current.MainWindow=welcome;welcome.Show();Close();}catch(Exception e){status.Text=e is ServerException?e.Message:"تعذر الاتصال بخدمة الشركة. أعد المحاولة.";}}
    static StackPanel Panel(string title){var p=new StackPanel();p.Children.Add(new TextBlock{Text=title,FontSize=26,FontWeight=FontWeights.Bold,Margin=new(0,20,0,16)});return p;}
    static DataGrid Grid(object rows,params (string,string)[] columns)
    {var g=new DataGrid{ItemsSource=(System.Collections.IEnumerable)rows,AutoGenerateColumns=false,IsReadOnly=true,CanUserAddRows=false,MinHeight=260,MaxHeight=570,SelectionMode=DataGridSelectionMode.Single};foreach(var c in columns)g.Columns.Add(new DataGridTextColumn{Header=c.Item1,Binding=new Binding(c.Item2),Width=new DataGridLength(1,DataGridLengthUnitType.Star)});return g;}
    async Task Dashboard()
    {
        var docs=await connection.Send<List<DocumentMetadata>>(HttpMethod.Get,"api/admin/documents");var users=await connection.Send<List<EmployeeRow>>(HttpMethod.Get,"api/admin/users");var p=Panel("متابعة الشركة");
        p.Children.Add(new TextBlock{Text=$"الموظفون المقبولون: {users.Count(x=>x.Approval==1)}    •    طلبات الانتظار: {users.Count(x=>x.Approval==0)}    •    المستندات المعروضة: {docs.Count}",Margin=new(0,0,0,20),FontSize=17});
        p.Children.Add(new TextBlock{Text="بيانات متابعة وإجماليات فقط. محتوى المستندات ومرفقاتها خاص بصاحب العمل.",Margin=new(0,0,0,14)});
        p.Children.Add(Grid(docs,("العنوان","Title"),("رقم المستند","Number"),("المشروع","Project"),("الشبكة","Network"),("الطرف","Counterparty"),("الإجمالي","TotalAmount"),("الكميات","TotalQuantity"),("آخر تحديث","UpdatedUtc")));content.Content=p;
    }
    async Task Users(bool pending)
    {
        var rows=await connection.Send<List<EmployeeRow>>(HttpMethod.Get,"api/admin/users");var p=Panel(pending?"طلبات إنشاء الحساب":"الموظفون ومتابعة النشاط");var grid=Grid(rows.Where(x=>x.Role==0&&(pending?x.Approval==0:x.Approval!=0)).ToList(),("الاسم","Name"),("الهاتف","Phone"),("الوظيفة","Job"),("الإدارة","Department"),("آخر اتصال","LastSeen"),("آخر عملية","LastAction"),("وقتها","LastActionAt"),("موقوف","Disabled"));p.Children.Add(grid);
        var note=new TextBox{MinHeight=65,TextWrapping=TextWrapping.Wrap,AcceptsReturn=true};p.Children.Add(new TextBlock{Text="ملاحظة خاصة بالأدمن",Margin=new(0,12,0,4)});p.Children.Add(note);grid.SelectionChanged+=(_,_)=>note.Text=(grid.SelectedItem as EmployeeRow)?.Note??"";
        var actions=new WrapPanel();p.Children.Add(actions);        if(!pending)actions.Children.Add(Button("إصدار كلمة مرور مؤقتة",async()=>{if(grid.SelectedItem is not EmployeeRow u)return;if(MessageBox.Show(this,"ستُلغى جلسات الموظف ويُطلب منه تغيير كلمة المرور بعد الدخول. متابعة؟","استعادة حساب",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;var r=await connection.Send<Dictionary<string,string>>(HttpMethod.Post,$"api/admin/users/{u.Id}/reset-password",new{});var box=new TextBox{Text=r["temporaryPassword"],IsReadOnly=true,Margin=new(20),FlowDirection=FlowDirection.LeftToRight};new Window{Owner=this,Title="كلمة مرور مؤقتة — سلّمها للموظف بأمان",Width=550,Height=180,Content=box,WindowStartupLocation=WindowStartupLocation.CenterOwner}.ShowDialog();}));
        foreach(var accept in new[]{true,false})actions.Children.Add(Button(accept?"قبول الحساب / حفظ الملاحظة":"رفض الحساب",async()=>{if(grid.SelectedItem is not EmployeeRow u)return;await connection.Send<object>(HttpMethod.Post,$"api/admin/users/{u.Id}/decision",new{accept,note=note.Text});await Users(pending);}));
        if(!pending){actions.Children.Add(Button("تفعيل / إيقاف الدخول",async()=>{if(grid.SelectedItem is not EmployeeRow u)return;await connection.Send<object>(HttpMethod.Post,$"api/admin/users/{u.Id}/enabled",new{enabled=u.Disabled});await Users(false);}));actions.Children.Add(Button("فتح الدردشة",()=>{if(grid.SelectedItem is EmployeeRow u)new ChatWindow(connection,u.Id,u.Name){Owner=this}.Show();return Task.CompletedTask;}));}content.Content=p;
    }
    async Task Invitations()
    {
        var p=Panel("دعوات الموظفين");
        p.Children.Add(new TextBlock{Text="الدعوة مرتبطة بالهاتف والبريد، صالحة 72 ساعة وتستخدم مرة واحدة. اعتماد الحساب لا يثبت ملكية الهاتف.",TextWrapping=TextWrapping.Wrap});
        var phone=new TextBox{FlowDirection=FlowDirection.LeftToRight};var email=new TextBox{FlowDirection=FlowDirection.LeftToRight};
        p.Children.Add(new TextBlock{Text="هاتف الموظف بالصيغة الدولية"});p.Children.Add(phone);p.Children.Add(new TextBlock{Text="بريد الموظف"});p.Children.Add(email);
        var code=new TextBox{IsReadOnly=true,FlowDirection=FlowDirection.LeftToRight,TextWrapping=TextWrapping.Wrap};
        p.Children.Add(Button("إصدار دعوة",async()=>{var result=await connection.Send<IssuedInvitation>(HttpMethod.Post,"api/admin/invitations",new{phone=phone.Text,email=email.Text});code.Text=result.Code;MessageBox.Show(this,"احفظ رمز الدعوة وسلّمه للموظف بقناة موثوقة. لن يعرضه الخادم مرة أخرى. تنتهي الدعوة: "+result.ExpiresUtc.ToLocalTime(),"صدرت الدعوة");}));
        p.Children.Add(new TextBlock{Text="رمز الدعوة — يظهر عند الإصدار فقط"});p.Children.Add(code);
        p.Children.Add(Button("نسخ رمز الدعوة",()=>{if(code.Text.Length>0)Clipboard.SetText(code.Text);return Task.CompletedTask;}));
        var rows=await connection.Send<List<InvitationRow>>(HttpMethod.Get,"api/admin/invitations");
        var grid=Grid(rows,("الهاتف","Phone"),("البريد","Email"),("تنتهي","ExpiresUtc"),("مستخدمة","Redeemed"),("ملغاة","Revoked"));p.Children.Add(grid);
        p.Children.Add(Button("إلغاء الدعوة المحددة",async()=>{if(grid.SelectedItem is InvitationRow row){await connection.Send<object>(HttpMethod.Delete,"api/admin/invitations/"+row.Id);await Invitations();}}));
        p.Children.Add(Button("تحديث القائمة",Invitations));content.Content=new ScrollViewer{Content=p};
    }
    async Task Activity()
    {
        var people=await connection.Send<List<EmployeeRow>>(HttpMethod.Get,"api/admin/users");var p=Panel("سجل عمليات الموظفين");
        var filters=new WrapPanel();var choices=new Dictionary<Guid,string>{{Guid.Empty,"جميع الموظفين"}};foreach(var person in people.Where(x=>x.Role==0))choices[person.Id]=person.Name;
        var actor=new ComboBox{ItemsSource=choices,DisplayMemberPath="Value",SelectedValuePath="Key",SelectedValue=Guid.Empty,MinWidth=240};filters.Children.Add(actor);p.Children.Add(filters);
        var grid=Grid(Array.Empty<ActivityRow>(),("المستخدم","Name"),("العملية","Action"),("المستند / الحساب","Target"),("التاريخ UTC","At"));p.Children.Add(grid);
        long before=long.MaxValue;var stack=new Stack<long>();var rows=new List<ActivityRow>();
        Button? newer=null,older=null;
        async Task Load(){rows=await connection.Send<List<ActivityRow>>(HttpMethod.Get,$"api/admin/activity?before={before}&actor={actor.SelectedValue}&limit=100");grid.ItemsSource=rows;if(newer!=null)newer.IsEnabled=stack.Count>0;if(older!=null)older.IsEnabled=rows.Count==100;}
        filters.Children.Add(Button("عرض / تحديث",async()=>{before=long.MaxValue;stack.Clear();await Load();}));
        var navigation=new WrapPanel();newer=new Button{Content="الصفحة الأحدث"};older=new Button{Content="الصفحة الأقدم"};newer.Click+=async(_,_)=>await Run(async()=>{if(stack.Count==0)return;before=stack.Pop();await Load();});older.Click+=async(_,_)=>await Run(async()=>{if(rows.Count<100)return;stack.Push(before);before=rows[^1].Id;await Load();});navigation.Children.Add(newer);navigation.Children.Add(older);p.Children.Add(navigation);
        content.Content=p;await Load();
    }
    async Task Catalog()
    {
        var rows=await connection.Send<List<CatalogItem>>(HttpMethod.Get,"api/catalog");var p=Panel("القوائم الموحدة للشركة");var grid=Grid(rows,("النوع","Kind"),("الاسم","Name"),("متاح","Active"),("مرتبط بأعمال","Used"));p.Children.Add(grid);
        var kinds=new Dictionary<string,string>{{"مشروع","project"},{"شبكة","network"},{"مورد / طرف","supplier"},{"صنف","item"},{"وحدة","unit"}};var kind=new ComboBox{ItemsSource=kinds,DisplayMemberPath="Key",SelectedValuePath="Value",SelectedIndex=0};var name=new TextBox();p.Children.Add(kind);p.Children.Add(name);CatalogItem? selected=null;
        var networkPanel=new WrapPanel{Margin=new(0,12,0,12)};var networkChoices=rows.Where(x=>x.Kind=="network").Select(x=>(Item:x,Box:new CheckBox{Content=x.Name+(x.Active?"":" — موقوفة"),Margin=new(8)})).ToList();
        foreach(var choice in networkChoices)networkPanel.Children.Add(choice.Box);
        p.Children.Add(new TextBlock{Text="شبكات المورد — اختر شبكة واحدة أو أكثر؛ تبقى المستندات السابقة دون تغيير."});p.Children.Add(networkPanel);
        kind.SelectionChanged+=(_,_)=>networkPanel.IsEnabled=(string?)kind.SelectedValue=="supplier";networkPanel.IsEnabled=false;
        grid.SelectionChanged+=(_,_)=>{selected=grid.SelectedItem as CatalogItem;foreach(var choice in networkChoices)choice.Box.IsChecked=selected?.NetworkIds?.Contains(choice.Item.Id)==true;if(selected!=null){name.Text=selected.Name;kind.SelectedValue=selected.Kind;}};
        var buttons=new WrapPanel();p.Children.Add(buttons);buttons.Children.Add(Button("عنصر جديد",()=>{selected=null;grid.UnselectAll();name.Clear();return Task.CompletedTask;}));
        buttons.Children.Add(Button("حفظ",async()=>{var id=selected?.Id??Guid.NewGuid();var networkIds=(string?)kind.SelectedValue=="supplier"?networkChoices.Where(x=>x.Box.IsChecked==true).Select(x=>x.Item.Id).ToArray():[];await connection.Send<object>(HttpMethod.Put,"api/admin/catalog/"+id,new CatalogItem(id,(string)kind.SelectedValue,name.Text,selected?.Active??true,selected?.Used??false,networkIds));await Catalog();}));
        buttons.Children.Add(Button("إيقاف / تفعيل",async()=>{if(selected==null)return;await connection.Send<object>(HttpMethod.Put,"api/admin/catalog/"+selected.Id,selected with{Active=!selected.Active});await Catalog();}));
        buttons.Children.Add(Button("حذف غير المرتبط",async()=>{if(selected==null)return;if(MessageBox.Show(this,"حذف هذا العنصر من القائمة؟","تأكيد الحذف",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;await connection.Send<object>(HttpMethod.Delete,"api/admin/catalog/"+selected.Id);await Catalog();}));content.Content=new ScrollViewer{Content=p,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    }
    async Task Settings()
    {
        var values=await connection.Send<Dictionary<string,string>>(HttpMethod.Get,"api/settings");var p=Panel("إعدادات الشركة • للمستندات الجديدة");
        foreach(var definition in new[]{("taxMode","طريقة احتساب المبالغ",new[]{"شاملة الضريبة","قبل الضريبة","إدخال يدوي"}), ("claimMode","طريقة المستخلص",new[]{"كميات الفترة الحالية","الكميات التراكمية","دعم الطريقتين"})})
        {
            p.Children.Add(new TextBlock{Text=definition.Item2,FontSize=18,Margin=new(0,12,0,8)});var options=new List<CheckBox>();int.TryParse(values.GetValueOrDefault(definition.Item1,"2"),out var index);
            foreach(var label in definition.Item3){var check=new CheckBox{Content=label,Margin=new(0,6,0,6)};options.Add(check);check.Click+=(_,_)=>{foreach(var other in options)other.IsChecked=other==check;};p.Children.Add(check);}options[Math.Clamp(index,0,2)].IsChecked=true;
            p.Children.Add(Button("حفظ "+definition.Item2,async()=>{var value=options.FindIndex(x=>x.IsChecked==true).ToString();await connection.Send<object>(HttpMethod.Put,"api/admin/settings/"+definition.Item1,new{value});}));
        }
        p.Children.Add(Button("إعداد قوالب المستخلصات والعقود والطلبات",async()=>{var templates=await connection.Send<TemplateCatalog>(HttpMethod.Get,"api/templates");new TemplateSettingsWindow(templates,connection){Owner=this}.ShowDialog();}));
        content.Content=new ScrollViewer{Content=p,VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
    }
    async Task Logout(){try{await connection.Logout();}catch(HttpRequestException){}var w=new WelcomeWindow();Application.Current.MainWindow=w;w.Show();Close();}
}
