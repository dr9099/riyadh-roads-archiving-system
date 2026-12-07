using System.Windows;
using System.Windows.Controls;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;
namespace Riyadh.Archive.Desktop;

public sealed class ScanWindow : Window
{
    readonly List<string> pages = [];
    readonly List<string> batches = [];
    readonly ListBox list = new() { MinHeight = 100 };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0,8,0,8) };
    readonly StackPanel actions = new();
    readonly ComboBox format = new() { ItemsSource = new[] { "PDF متعدد الصفحات", "صور مستقلة" }, SelectedIndex = 0 };
    readonly Button cancelScan = new() { Content = "إيقاف المسح وإرجاع الصفحات المكتملة", IsEnabled = false };
    CancellationTokenSource? capture;
    bool attached;
    bool loading=true;
    readonly string draftRoot;
    readonly Action requireWrite;

    public ScanWindow(ArchiveStore store, ArchiveDocument document, string reason,Action requireWrite)
    {
        this.requireWrite=requireWrite;
        draftRoot=ScanCapture.AccountDirectory(document.UserId,document.Id);
        Title = "مسح صفحات السند"; Width = 780; Height = 650;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var root = new DockPanel { Margin = new Thickness(20) }; Content = root;
        var footer = new StackPanel(); DockPanel.SetDock(footer,Dock.Bottom); root.Children.Add(footer);
        footer.Children.Add(status); footer.Children.Add(cancelScan);
        var attach = new Button { Content = "إرفاق بالسند" }; footer.Children.Add(attach);
        var header = new StackPanel(); DockPanel.SetDock(header,Dock.Top); root.Children.Add(header);
        header.Children.Add(new TextBlock { Text = "امسح الصفحات، ثم راجع ترتيبها واختر طريقة حفظها.", FontSize = 22 }); header.Children.Add(format);
        var grid = new Grid(); grid.ColumnDefinitions.Add(new(){Width=new GridLength(1,GridUnitType.Star)}); grid.ColumnDefinitions.Add(new(){Width=new GridLength(270)}); root.Children.Add(grid);
        grid.Children.Add(list);
        var scrolling = new ScrollViewer { Content=actions,VerticalScrollBarVisibility=ScrollBarVisibility.Auto }; Grid.SetColumn(scrolling,1); grid.Children.Add(scrolling);
        Button("مسح عبر TWAIN / مغذّي الصفحات", async () =>
        {
            var directory = ScanCapture.CreateDirectory(document.UserId,document.Id); batches.Add(directory);
            using var cancellation = new CancellationTokenSource(); capture = cancellation;
            actions.IsEnabled = attach.IsEnabled = format.IsEnabled = false; cancelScan.IsEnabled = true;
            status.Text = "اختر الجهاز في نافذة TWAIN. يمكن إيقاف التعريف من هنا إذا لم يستجب.";
            try
            {
                var exit = await ScanCapture.RunAsync(ScanCapture.StartInfo(directory),cancellation.Token);
                var captured = await Task.Run(() => ScanCapture.CompletedPages(directory));
                pages.AddRange(captured.Pages); Refresh();
                status.Text = exit == 0 ? $"أضيفت {captured.Pages.Count} صفحة. راجعها قبل الإرفاق." : $"توقفت عملية المسح؛ استُرجعت {captured.Pages.Count} صفحة مكتملة. راجعها، ويمكنك المتابعة عبر WIA أو استيراد ملفات برنامج السكنر.";
                if(captured.Rejected>0)status.Text+=$" استُبعدت {captured.Rejected} صفحة غير سليمة أو متجاوزة للحجم؛ أعد مسحها.";
            }
            finally { capture=null; actions.IsEnabled=attach.IsEnabled=format.IsEnabled=true; cancelScan.IsEnabled=false; }
        });
        Button("مسح صفحة عبر WIA", () =>
        {
            var file=WiaScanner.Scan();
            if(file is not null)
            {
                try
                {
                    var directory=ScanCapture.CreateDirectory(document.UserId,document.Id);batches.Add(directory);
                    using(var input=File.OpenRead(file))ScanCapture.SavePage(directory,1,input);
                    pages.AddRange(ScanCapture.CompletedPages(directory).Pages);Refresh();status.Text="أضيفت الصفحة وحُفظت كمسودة مسح مشفرة. راجعها قبل الإرفاق.";
                }
                finally{TryDelete(file);}
            }
        });
        Button("معاينة الصفحة المحددة", () => { if(list.SelectedIndex>=0)AttachmentPreview.Confirm(this,"صفحة ممسوحة.png",ScanCapture.ReadPage(pages[list.SelectedIndex])); },false);
        Button("نقل الصفحة لأعلى", () => Move(-1)); Button("نقل الصفحة لأسفل", () => Move(1));
        Button("حذف الصفحة المحددة", () =>
        {
            var index=list.SelectedIndex;if(index<0)return;
            if(MessageBox.Show(this,"حذف هذه الصفحة من المسح الحالي؟","حذف صفحة",MessageBoxButton.YesNo)!=MessageBoxResult.Yes)return;
            File.Delete(pages[index]);pages.RemoveAt(index);Refresh();
        });
        actions.Children.Add(new TextBlock { Text="إذا لم يظهر الجهاز، استخدم WIA أو برنامج السكنر ثم استورد PDF أو الصور من شاشة المستند. يدعم TWAIN الأجهزة ذات التعريف المتوافق مع معمارية التطبيق.", Margin=new Thickness(8) });
        cancelScan.Click+=(_,_)=>{capture?.Cancel();cancelScan.IsEnabled=false;status.Text="جارٍ إيقاف عملية المسح مع الاحتفاظ بالصفحات المكتملة…";};
        attach.Click+=(_,_) =>
        {
            try
            {
                requireWrite();
                if(pages.Count==0)throw new InvalidOperationException("أضف صفحة أولاً.");
                if(format.SelectedIndex==1)
                {
                    // Remove successfully attached pages so retry cannot attach them twice.
                    while(pages.Count>0)
                    {
                        var page=pages[0];var bytes=ScanCapture.ReadPage(page);
                        var temporary=Path.Combine(Path.GetTempPath(),"RiyadhScan-"+Guid.NewGuid().ToString("N")+".png");
                        try
                        {
                            var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
                            if(!document.Attachments.Any(a=>a.Sha256==hash)){File.WriteAllBytes(temporary,bytes);store.Import(document,temporary,reason);}
                        }
                        finally{TryDelete(temporary);System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);}
                        pages.RemoveAt(0);TryDelete(page);Refresh();
                    }
                }
                else
                {
                    var pdf=Path.Combine(Path.GetTempPath(),"RiyadhScan-"+Guid.NewGuid().ToString("N")+".pdf");
                    try
                    {
                        PdfOutput.WriteScans(pdf,pages);
                        if(!AttachmentPreview.Confirm(this,"سند ممسوح.pdf",File.ReadAllBytes(pdf)))return;
                        using var input=File.OpenRead(pdf);var hash=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(input));
                        if(!document.Attachments.Any(a=>a.Sha256==hash))store.Import(document,pdf,reason);
                    }
                    finally { TryDelete(pdf); }
                }
                attached=true; Close();
            }
            catch(Exception ex){status.Text=ex.Message;}
        };
        Closing+=(_,e)=>
        {
            if(loading){e.Cancel=true;return;}
            if(capture is not null){e.Cancel=true;capture.Cancel();status.Text="جارٍ إيقاف المسح. راجع الصفحات المسترجعة قبل الإغلاق.";return;}
        };
        Closed+=(_,_) =>
        {
            if(attached)foreach(var path in pages)TryDelete(path);
            // Only our own flat session directories; no recursive deletion of a supplied path.
            foreach(var directory in batches)
                try { if(Directory.EnumerateFiles(directory,"*.rrscan").Any())continue;foreach(var file in Directory.EnumerateFiles(directory))TryDelete(file);Directory.Delete(directory,false); } catch(IOException){} catch(UnauthorizedAccessException){}
        };
        Loaded+=async(_,_)=>
        {
            actions.IsEnabled=attach.IsEnabled=false;
            try
            {
                var recovered=await Task.Run(()=>ScanCapture.Recover(document.UserId,document.Id).Select(dir=>(Directory:dir,Batch:ScanCapture.CompletedPages(dir))).ToArray());
                foreach(var batch in recovered){batches.Add(batch.Directory);pages.AddRange(batch.Batch.Pages);}
                var ordered=ScanCapture.ApplyOrder(draftRoot,pages).ToArray();pages.Clear();pages.AddRange(ordered);
                Refresh();if(pages.Count>0)status.Text=$"استُعيدت {pages.Count} صفحة غير مرفقة من مسودة المسح. تبقى محفوظة عند إغلاق النافذة؛ لحذف صفحة استخدم زر الحذف.";
                if(recovered.Any(x=>x.Batch.Rejected>0))status.Text+=" توجد صفحات تالفة لم تُعرض؛ احتفظ بمجلد بيانات التطبيق وتواصل مع الدعم.";
            }
            catch(Exception){status.Text="تعذر استرجاع مسودة المسح. احتفظ ببيانات التطبيق وتواصل مع الدعم.";}
            finally{loading=false;actions.IsEnabled=attach.IsEnabled=true;}
        };
    }

    void Button(string text,Action action,bool write=true)=>Button(text,()=>{action();return Task.CompletedTask;},write);
    void Button(string text,Func<Task> action,bool write=true)
    {
        var button=new Button{Content=text};actions.Children.Add(button);
        button.Click+=async(_,_)=>{try{if(write)requireWrite();await action();}catch(Exception ex){status.Text=ex.Message;}};
    }
    void Refresh(){ScanCapture.SaveOrder(draftRoot,pages);var index=list.SelectedIndex;list.ItemsSource=pages.Select((_,i)=>"صفحة "+(i+1)).ToArray();list.SelectedIndex=pages.Count>0?Math.Clamp(index,0,pages.Count-1):-1;}
    void Move(int direction){var from=list.SelectedIndex;var to=from+direction;if(from<0||to<0||to>=pages.Count)return;(pages[from],pages[to])=(pages[to],pages[from]);Refresh();list.SelectedIndex=to;}
    static void TryDelete(string path){try{File.Delete(path);}catch(IOException){}catch(UnauthorizedAccessException){}}
}
