using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Riyadh.Archive.Core;
namespace Riyadh.Archive.Desktop;
public sealed class ChatWindow:Window
{
    readonly ServerConnection connection;readonly Guid other;readonly StackPanel messages=new();readonly TextBlock status=new();readonly TextBox input=new(){AcceptsReturn=true,MinHeight=70,TextWrapping=TextWrapping.Wrap};readonly DispatcherTimer timer=new(){Interval=TimeSpan.FromSeconds(10)};bool loading,closed;Guid? fileId;string? fileName;
    public ChatWindow(ServerConnection connection,Guid other,string name)
    {
        this.connection=connection;this.other=other;Title="دردشة خاصة • "+name;Width=450;Height=700;WindowStartupLocation=WindowStartupLocation.CenterOwner;
        var root=new DockPanel{Margin=new(18)};var bottom=new StackPanel();DockPanel.SetDock(bottom,Dock.Bottom);bottom.Children.Add(status);bottom.Children.Add(input);
        var attach=new Button{Content="إرفاق ملف"};attach.Click+=async(_,_)=>{try{var picker=new OpenFileDialog();if(picker.ShowDialog(this)!=true)return;var info=new FileInfo(picker.FileName);if(info.Length>64*1024*1024)throw new InvalidOperationException("الحد الأقصى 64 ميجابايت.");fileId=Guid.NewGuid();fileName=info.Name;await connection.Upload(fileId.Value,await File.ReadAllBytesAsync(info.FullName));status.Text="المرفق جاهز: "+fileName;}catch(Exception e){fileId=null;fileName=null;status.Text=e is ServerException or InvalidOperationException?e.Message:"تعذر رفع الملف.";}};bottom.Children.Add(attach);
        var send=new Button{Content="إرسال"};send.Click+=async(_,_)=>{send.IsEnabled=false;try{await connection.Send<ChatMessage>(HttpMethod.Post,"api/chat",new SendChat(other,input.Text,fileId?.ToString(),fileName));input.Clear();fileId=null;fileName=null;await Refresh();}catch(Exception e){status.Text=e is ServerException?e.Message:"تعذر إرسال الرسالة. النص محفوظ في النافذة.";}finally{send.IsEnabled=true;}};bottom.Children.Add(send);root.Children.Add(bottom);root.Children.Add(new ScrollViewer{Content=messages,VerticalScrollBarVisibility=ScrollBarVisibility.Auto});Content=root;
        timer.Tick+=async(_,_)=>await Refresh();Loaded+=async(_,_)=>{timer.Start();await Refresh();};Closed+=(_,_)=>{closed=true;timer.Stop();};
    }
    async Task Refresh()
    {
        if(loading||closed)return;loading=true;try{var rows=await connection.Send<List<ChatMessage>>(HttpMethod.Get,"api/chat/"+other);if(closed)return;messages.Children.Clear();foreach(var m in rows){var p=new StackPanel{Margin=new(0,8,0,8)};p.Children.Add(new TextBlock{Text=(m.Sender==connection.Session!.User.Id?"أنت":"الطرف الآخر")+" • "+m.AtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),FontSize=11});p.Children.Add(new TextBlock{Text=m.Text,TextWrapping=TextWrapping.Wrap});if(Guid.TryParse(m.FileId,out var id)){var b=new Button{Content="حفظ المرفق: "+m.FileName};b.Click+=async(_,_)=>{try{var picker=new SaveFileDialog{FileName=Path.GetFileName(m.FileName??"attachment")};if(picker.ShowDialog(this)==true)await File.WriteAllBytesAsync(picker.FileName,await connection.Download(id));}catch(Exception){status.Text="تعذر حفظ المرفق.";}};p.Children.Add(b);}messages.Children.Add(p);}status.Text="محادثة خاصة بين الطرفين";}catch(Exception e){status.Text=e is ServerException?e.Message:"تعذر تحديث المحادثة.";}finally{loading=false;}
    }
}
