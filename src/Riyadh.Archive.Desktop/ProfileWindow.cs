using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Desktop;
public sealed class ProfileWindow:Window
{
    public ProfileWindow(ServerConnection connection)
    {
        Title="إعدادات حسابي";Width=520;Height=670;WindowStartupLocation=WindowStartupLocation.CenterOwner;var p=new StackPanel{Margin=new(24)};Content=p;
        p.Children.Add(new TextBlock{Text=connection.Session!.User.Name,FontSize=23});p.Children.Add(new TextBlock{Text="الاسم يعدله مالك النظام فقط.",Margin=new(0,8,0,18)});
        var email=new TextBox{Text=connection.Session.User.Email};p.Children.Add(new TextBlock{Text="البريد الإلكتروني"});p.Children.Add(email);p.Children.Add(new TextBlock{Text="رقم الهاتف الجديد — اختياري"});var phone=new TextBox();p.Children.Add(phone);var code=new TextBox();var password=new PasswordBox();string? challenge=null,ticket=null;var status=new TextBlock{TextWrapping=TextWrapping.Wrap};
        void Button(string title,Func<Task> action){var b=new Button{Content=title};b.Click+=async(_,_)=>{b.IsEnabled=false;try{await action();}catch(Exception e){status.Text=e is ServerException or InvalidOperationException?e.Message:"تعذر الاتصال بخدمة الشركة.";}finally{b.IsEnabled=true;}};p.Children.Add(b);}
        Button("إرسال رمز إلى الهاتف الجديد",async()=>{var result=await connection.Send<Challenge>(HttpMethod.Post,"api/auth/otp",new OtpRequest(phone.Text,"change-phone"));challenge=result.ChallengeId;ticket=null;status.Text="تم إرسال الرمز.";});p.Children.Add(code);
        Button("تحقق من الهاتف الجديد",async()=>{if(challenge==null)throw new InvalidOperationException("اطلب الرمز أولاً.");var result=await connection.Send<Ticket>(HttpMethod.Post,"api/auth/verify",new OtpVerify(challenge,code.Text));ticket=result.Value;status.Text="تم التحقق من الرقم الجديد.";});
        p.Children.Add(new TextBlock{Text="كلمة المرور الحالية لتأكيد التغيير"});p.Children.Add(password);
        Button("حفظ بيانات الحساب",async()=>{if(phone.Text.Length>0&&ticket==null)throw new InvalidOperationException("تحقق من الرقم الجديد أولاً.");await connection.Send<object>(HttpMethod.Post,"api/profile",new{email=email.Text,password=password.Password,phoneTicket=ticket});password.Clear();status.Text="تم الحفظ. استخدم البيانات الجديدة عند تسجيل الدخول التالي.";});
        Button("تغيير كلمة المرور",()=>{new AccountWindow(connection,"change"){Owner=this}.ShowDialog();return Task.CompletedTask;});p.Children.Add(status);
    }
    sealed record Challenge(string ChallengeId);
    sealed record Ticket([property:System.Text.Json.Serialization.JsonPropertyName("ticket")]string Value);
}
