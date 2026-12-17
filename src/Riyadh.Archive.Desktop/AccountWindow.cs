using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Desktop;
public sealed class AccountWindow:Window
{
    readonly ServerConnection connection;readonly string mode;readonly StackPanel panel=new(){Margin=new(28)};readonly TextBlock status=new(){Margin=new(0,12,0,0)};
    readonly Dictionary<string,TextBox> fields=[];readonly PasswordBox password=new();readonly PasswordBox confirm=new();readonly PasswordBox old=new();
    public AccountWindow(ServerConnection server,string operation)
    {
        connection=server;mode=operation;Title=mode=="register"?"إنشاء حساب":mode=="change"?"تغيير كلمة المرور":"استعادة كلمة المرور";Width=540;Height=mode=="register"?810:610;WindowStartupLocation=WindowStartupLocation.CenterOwner;Content=new ScrollViewer{Content=panel};
        if(mode=="reset"){Height=300;panel.Children.Add(new TextBlock{Text="لاستعادة حسابك، تواصل مع أدمن الشركة ليصدر كلمة مرور مؤقتة. ستُطلب منك إعادة تعيينها بعد الدخول.",TextWrapping=TextWrapping.Wrap});return;}
        if(mode!="change")
        {
            if(mode=="register"){Field("name","الاسم الكامل");Field("email","البريد الإلكتروني");Field("job","المسمى الوظيفي");Field("department","الإدارة / المدير");}
            Field("phone","رقم الهاتف المسجل في الدعوة — لا يثبت ملكية الرقم");
            Field("invitation","رمز الدعوة الذي استلمته من الأدمن");
        }
        else{panel.Children.Add(new TextBlock{Text="كلمة المرور الحالية أو المؤقتة"});panel.Children.Add(old);if(connection.Session?.User is {Role:AccountRole.Administrator,MustChangePassword:true})Field("identity","البريد الجديد للدخول — تغيير بيانات الأدمن الافتراضية");}
        panel.Children.Add(new TextBlock{Text="كلمة المرور الجديدة — 12 حرفاً على الأقل"});panel.Children.Add(password);panel.Children.Add(new TextBlock{Text="تأكيد كلمة المرور"});panel.Children.Add(confirm);Button("حفظ",Save);panel.Children.Add(status);
    }
    void Field(string id,string label){panel.Children.Add(new TextBlock{Text=label});var box=new TextBox();fields[id]=box;panel.Children.Add(box);}
    void Button(string caption,Func<Task> action){var b=new Button{Content=caption};b.Click+=async(_,_)=>{b.IsEnabled=false;try{await action();}catch(Exception ex){status.Text=ex is ServerException or InvalidOperationException?ex.Message:"تعذر الاتصال بخدمة الشركة.";}finally{b.IsEnabled=true;}};panel.Children.Add(b);}
    async Task Save()
    {
        if(password.Password!=confirm.Password||password.Password.Length<12)throw new InvalidOperationException("تأكد من تطابق كلمتي المرور وأن الطول 12 حرفاً على الأقل.");
        if(mode=="change")await connection.Send<object>(HttpMethod.Post,"api/auth/change-password",new PasswordChange(old.Password,password.Password,fields.GetValueOrDefault("identity")?.Text));
        else await connection.Send<object>(HttpMethod.Post,"api/auth/register-invite",new{name=fields["name"].Text,phone=fields["phone"].Text,email=fields["email"].Text,password=password.Password,job=fields["job"].Text,department=fields["department"].Text,inviteCode=fields["invitation"].Text});
        MessageBox.Show(this,mode=="register"?"تم تفعيل الحساب بدعوة الأدمن. يمكنك تسجيل الدخول.":"تم تغيير كلمة المرور. سجّل الدخول مجدداً.","تم الحفظ");Close();
    }


}
