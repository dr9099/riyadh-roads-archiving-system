using System.Windows;
using System.Windows.Controls;
using Riyadh.Archive.Storage;
namespace Riyadh.Archive.Desktop;
public sealed class CloudBackupWindow:Window
{
    public CloudBackupWindow(ServerConnection connection,ArchiveStore store)
    {
        Title="نسخ Google Drive";Width=720;Height=650;WindowStartupLocation=WindowStartupLocation.CenterOwner;var p=new StackPanel{Margin=new(24)};Content=p;
        p.Children.Add(new TextBlock{Text="نسخة مشفرة في حساب Google الخاص بك",FontSize=24});p.Children.Add(new TextBlock{Text="لا يحصل التطبيق على كلمة مرور Gmail. وافق على الربط في متصفح Google؛ الملفات تُرفع بعد تشفيرها بعبارة حماية تختارها.",TextWrapping=TextWrapping.Wrap,Margin=new(0,12,0,18)});
        var password=new PasswordBox();p.Children.Add(new TextBlock{Text="عبارة حماية النسخة — 12 حرفاً على الأقل"});p.Children.Add(password);var files=new ListBox{DisplayMemberPath="Name",MinHeight=170,MaxHeight=230};var status=new TextBlock{TextWrapping=TextWrapping.Wrap};
        void Button(string title,Func<Task> action){var b=new Button{Content=title};b.Click+=async(_,_)=>{b.IsEnabled=false;try{await action();}catch(Exception e){status.Text=e is InvalidOperationException?e.Message:"تعذر إكمال النسخ السحابي. لم تُستبدل أعمالك المحلية.";}finally{b.IsEnabled=true;}};p.Children.Add(b);}
        Button("ربط / تبديل حساب Google",async()=>{using var drive=new DriveBackup(store.UserId);await drive.Connect();status.Text="تم ربط حساب التخزين.";});
        Button("نسخ أعمالي إلى السحابة",async()=>
        {
            using var drive=new DriveBackup(store.UserId);var safeName=string.Concat(connection.Session!.User.Name.Select(c=>Path.GetInvalidFileNameChars().Contains(c)?'_':c));var folder=Path.Combine(ServerConnection.Root,store.UserId.ToString("N"),"Backups");Directory.CreateDirectory(folder);var path=Path.Combine(folder,$"{safeName}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.rrbackup");BackupArchive.Write(path,store,password.Password);status.Text="جارٍ رفع النسخة المشفرة…";await drive.Upload(path);password.Clear();status.Text="تم رفع النسخة. احتُفظ أيضاً بنسخة مشفرة محلية في مجلد بيانات الحساب.";
        });
        Button("عرض النسخ السحابية",async()=>{using var drive=new DriveBackup(store.UserId);files.ItemsSource=await drive.List();status.Text="اختر النسخة ثم افتح معاينة الاستعادة.";});p.Children.Add(files);
        Button("معاينة النسخة المحددة للاستعادة",async()=>
        {
            if(files.SelectedItem is not DriveFile file)throw new InvalidOperationException("اختر نسخة من القائمة.");using var drive=new DriveBackup(store.UserId);var path=Path.Combine(Path.GetTempPath(),"RiyadhBackup-"+Guid.NewGuid().ToString("N")+".rrbackup");try{await drive.Download(file,path);using var backup=new BackupArchive(path,password.Password);new RestoreWindow(store,backup.Manifest,backup.Attachment,backup.History){Owner=this}.ShowDialog();}finally{if(File.Exists(path))File.Delete(path);}
        });
        Button("إلغاء ربط Google",async()=>{using var drive=new DriveBackup(store.UserId);await drive.Disconnect();files.ItemsSource=null;status.Text="تم إلغاء الربط.";});p.Children.Add(status);
    }
}
