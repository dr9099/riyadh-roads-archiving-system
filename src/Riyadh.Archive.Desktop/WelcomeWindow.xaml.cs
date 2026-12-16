using System.Windows;
using System.Net.Http;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Desktop;
public partial class WelcomeWindow : Window
{
    ServerConnection? connection;
    public WelcomeWindow()
    {
        InitializeComponent();
        try{connection=new();if(connection.Session!=null){Identity.Text=connection.Session.User.Phone;ResumeButton.Visibility=Visibility.Visible;}}
        catch(Exception ex){Message.Text=ex is InvalidOperationException?ex.Message:"تعذر قراءة إعداد اتصال التطبيق. تواصل مع مسؤول النظام.";LoginButton.IsEnabled=false;}
    }
    async void Login_Click(object sender,RoutedEventArgs e)
    {
        if(connection==null)return;LoginButton.IsEnabled=false;
        try
        {
            var response=await connection.Login(Identity.Text,Password.Password);
            if(response.User.MustChangePassword){new AccountWindow(connection,"change"){Owner=this}.ShowDialog();Password.Clear();Message.Text="أكمل تغيير كلمة المرور ثم سجّل الدخول بكلمة المرور الجديدة.";return;}
            Password.Clear();Enter();
        }
        catch(Exception ex){Message.Text=ex is ServerException?ex.Message:"تعذر الاتصال بخدمة الشركة. تحقق من الإنترنت ثم حاول مجدداً.";}
        finally{LoginButton.IsEnabled=true;}
    }
    async void Resume_Click(object sender,RoutedEventArgs e)
    {
        if(connection?.Session==null)return;
        try{if(connection.Session.User.Role==AccountRole.Employee){try{await connection.Renew();}catch(HttpRequestException){}catch(TaskCanceledException){}}Enter();}
        catch(Exception ex){Message.Text=ex is ServerException?ex.Message:"تعذر استئناف الجلسة. سجّل الدخول مجدداً.";}
    }
    void Enter()
    {
        if(connection?.Session==null)return;Window window=connection.Session.User.Role==AccountRole.Employee?new MainWindow(connection):new AdminWindow(connection);
        Application.Current.MainWindow=window;window.Show();Close();
    }
    void Register_Click(object sender,RoutedEventArgs e){if(connection!=null)new AccountWindow(connection,"register"){Owner=this}.ShowDialog();}
    void Reset_Click(object sender,RoutedEventArgs e){if(connection!=null)new AccountWindow(connection,"reset"){Owner=this}.ShowDialog();}
    void Notices_Click(object sender,RoutedEventArgs e)=>EmbeddedNotices.Show(this);
}
