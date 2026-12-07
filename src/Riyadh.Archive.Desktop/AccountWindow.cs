using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Desktop;
public sealed class AccountWindow:Window
{
    readonly ServerConnection connection;readonly string mode;readonly StackPanel panel=new(){Margin=new(28)};readonly TextBlock status=new(){Margin=new(0,12,0,0)};
    readonly Dictionary<string,TextBox> fields=[];readonly PasswordBox password=new();readonly PasswordBox confirm=new();readonly PasswordBox old=new();string? challenge,ticket;
    public AccountWindow(ServerConnection server,string operation)
    {
        connection=server;mode=operation;Title=mode=="register"?"إنشاء حساب":mode=="change"?"تغيير كلمة المرور":"استعادة كلمة المرور";Width=540;Height=mode=="register"?810:610;WindowStartupLocation=WindowStartupLocation.CenterOwner;Content=new ScrollViewer{Content=panel};
        if(mode!="change")
        {
            if(mode=="register"){Field("name","الاسم الكامل");Field("email","البريد الإلكتروني");Field("job","المسمى الوظيفي");Field("department","الإدارة / المدير");}
            Field("phone","رقم الهاتف بالصيغة الدولية");Button("إرسال رمز واتساب",async()=>{var r=await connection.Send<Challenge>(HttpMethod.Post,"api/auth/otp",new OtpRequest(fields["phone"].Text,mode));challenge=r.ChallengeId;status.Text="أُرسل الرمز. أدخله للتحقق.";});
            Field("code","رمز التحقق");Button("تحقق من الرمز",async()=>{if(challenge==null)throw new InvalidOperationException("اطلب الرمز أولاً.");var r=await connection.Send<TicketResponse>(HttpMethod.Post,"api/auth/verify",new OtpVerify(challenge,fields["code"].Text));ticket=r.Ticket;status.Text="تم التحقق من الرقم.";});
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
        else{if(ticket==null)throw new InvalidOperationException("تحقق من رقم الهاتف أولاً.");if(mode=="register")await connection.Send<object>(HttpMethod.Post,"api/auth/register",new RegisterRequest(fields["name"].Text,fields["phone"].Text,fields["email"].Text,password.Password,fields["job"].Text,fields["department"].Text,ticket));else await connection.Send<object>(HttpMethod.Post,"api/auth/reset",new PasswordReset(ticket,password.Password));}
        MessageBox.Show(this,mode=="register"?"تم تقديم طلب الحساب. انتظر موافقة الأدمن.":"تم تغيير كلمة المرور. سجّل الدخول مجدداً.","تم الحفظ");Close();
    }
    sealed record Challenge(string ChallengeId);
    sealed record TicketResponse(string Ticket);
}
