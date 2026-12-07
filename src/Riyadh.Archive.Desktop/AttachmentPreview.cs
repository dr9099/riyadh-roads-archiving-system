using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Imaging;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Desktop;
static class AttachmentPreview
{
    public static bool Confirm(Window owner,string name,byte[] bytes)=>View(owner,name,bytes,true);
    public static void Show(Window owner,Attachment item,byte[] bytes)=>View(owner,item.FileName,bytes,false);
    static bool View(Window owner,string name,byte[] bytes,bool confirm)
    {
        bool accepted=false;string? temporary=null;var panel=new DockPanel{Margin=new Thickness(20)};
        var actions=new StackPanel{Orientation=Orientation.Horizontal};DockPanel.SetDock(actions,Dock.Bottom);panel.Children.Add(actions);
        var window=new Window{Owner=owner,Title="معاينة — "+name,Width=900,Height=760,WindowStartupLocation=WindowStartupLocation.CenterOwner,Content=panel};
        var close=new Button{Content=confirm?"إرفاق بالسند":"إغلاق"};close.Click+=(_,_)=>{accepted=true;window.Close();};actions.Children.Add(close);
        if(confirm){var cancel=new Button{Content="إلغاء"};cancel.Click+=(_,_)=>window.Close();actions.Children.Add(cancel);}
        if(Path.GetExtension(name).Equals(".pdf",StringComparison.OrdinalIgnoreCase))
        {
            var p=new StackPanel();p.Children.Add(new TextBlock{Text=$"{name}\nPDF • {bytes.Length/1024:N0} KB\n\nمعاينة PDF في هذه النسخة تستخدم قارئ الجهاز. افتح الملف وافحصه قبل تأكيد الإرفاق.",FontSize=18,TextWrapping=TextWrapping.Wrap});
            var open=new Button{Content="فتح في قارئ PDF"};open.Click+=(_,_)=>
            {
                try{temporary??=Path.Combine(Path.GetTempPath(),"RiyadhArchive-"+Guid.NewGuid().ToString("N")+".pdf");File.WriteAllBytes(temporary,bytes);Process.Start(new ProcessStartInfo(temporary){UseShellExecute=true});}
                catch(Exception ex){MessageBox.Show(window,ex.Message,"تعذر فتح المعاينة");}
            };p.Children.Add(open);panel.Children.Add(p);
        }
        else
        {
            using var stream=new MemoryStream(bytes);var decoder=BitmapDecoder.Create(stream,BitmapCreateOptions.DelayCreation,BitmapCacheOption.None);var frame=decoder.Frames[0];int width=frame.PixelWidth,height=frame.PixelHeight;if(width<1||height<1||width>60000||height>60000)throw new InvalidDataException("أبعاد الصورة غير مدعومة.");stream.Position=0;var image=new BitmapImage();image.BeginInit();if(width>=height)image.DecodePixelWidth=Math.Min(width,1600);else image.DecodePixelHeight=Math.Min(height,1600);image.CacheOption=BitmapCacheOption.OnLoad;image.StreamSource=stream;image.EndInit();image.Freeze();
            panel.Children.Add(new ScrollViewer{Content=new Image{Source=image,Stretch=System.Windows.Media.Stretch.Uniform},VerticalScrollBarVisibility=ScrollBarVisibility.Auto});
        }
        try{window.ShowDialog();}finally{if(temporary!=null){try{File.Delete(temporary);}catch(IOException){MessageBox.Show(owner,"قارئ PDF ما زال يستخدم ملف المعاينة المؤقت. أغلقه ثم احذف الملف:\n"+temporary,"ملف المعاينة");}}}
        return accepted;
    }
}
static class WiaScanner
{
    public static string? Scan()
    {
        var type=Type.GetTypeFromProgID("WIA.CommonDialog")??throw new InvalidOperationException("خدمة WIA غير متاحة على هذا الجهاز. استخدم برنامج السكنر ثم استورد الملف.");
        object? dialog=null,image=null;
        try
        {
            dialog=Activator.CreateInstance(type)!;
            image=((dynamic)dialog).ShowAcquireImage(1,0,0,"{B96B3CAF-0728-11D3-9D7B-0000F81EF32E}",false,true,false);
            if(image==null)return null;var path=Path.Combine(Path.GetTempPath(),"RiyadhScan-"+Guid.NewGuid().ToString("N")+".png");((dynamic)image).SaveFile(path);return path;
        }
        catch(COMException ex){throw new InvalidOperationException("تعذر إتمام المسح. تحقق من اتصال السكنر وتعريفه أو استخدم الاستيراد من ملف. "+ex.Message,ex);}
        finally{if(image!=null&&Marshal.IsComObject(image))Marshal.FinalReleaseComObject(image);if(dialog!=null&&Marshal.IsComObject(dialog))Marshal.FinalReleaseComObject(dialog);}
    }
}
