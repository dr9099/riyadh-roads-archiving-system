using NTwain;
using NTwain.Data;
using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;

namespace Riyadh.Archive.Desktop;

// Runs only in --scan-twain. Never opens the employee database, credentials, or server connection.
internal sealed class TwainScanWindow : Window
{
    readonly string directory;
    readonly ComboBox sources = new() { DisplayMemberPath = "Name" };
    readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    readonly Button scan = new() { Content = "بدء المسح" };
    TwainSession? session;
    int count;
    volatile bool stop;
    bool closing;
    bool failed;

    internal TwainScanWindow(string directory,int parentId,long parentStarted)
    {
        this.directory = directory;
        Title = "اختيار السكنر — TWAIN"; Width = 600; Height = 390;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        var panel = new StackPanel { Margin = new Thickness(24) };
        Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(new TextBlock { Text = "اختر السكنر. إعدادات المغذي التلقائي والوجهين والدقة تظهر في نافذة تعريف الجهاز عند دعمها.", FontSize = 18 });
        panel.Children.Add(sources); panel.Children.Add(scan); panel.Children.Add(status);
        var cancel = new Button { Content = "إنهاء وإرجاع الصفحات المكتملة" };
        cancel.Click += (_, _) => Close(); panel.Children.Add(cancel);
        scan.Click += (_, _) => BeginScan();
        Loaded += (_, _) => Initialize();
        Closing += (_, e) =>
        {
            if (closing) return;
            e.Cancel = true; stop = true; scan.IsEnabled = false;
            status.Text = "جارٍ إنهاء المسح. إن لم يستجب التعريف، استخدم إيقاف المسح في النافذة الرئيسية.";
            _ = FinishAsync();
        };
        var lifetime=new CancellationTokenSource();Closed+=(_,_)=>lifetime.Cancel();
        _=Task.Run(async()=>
        {
            try
            {
                while(!lifetime.IsCancellationRequested)
                {
                    await Task.Delay(2000,lifetime.Token);
                    var alive=false;
                    try{using var parent=Process.GetProcessById(parentId);alive=!parent.HasExited&&parent.StartTime.ToUniversalTime().Ticks==parentStarted;}catch(ArgumentException){}catch(InvalidOperationException){}catch(System.ComponentModel.Win32Exception){}
                    if(alive)continue;
                    stop=true;_ = Dispatcher.BeginInvoke(()=>Close());
                    await Task.Delay(5000,lifetime.Token);
                    // Parent crashed and a native driver may be hung. Complete pages are already durable.
                    Environment.Exit(3);
                }
            }
            catch(OperationCanceledException){}
        });
    }

    void Initialize()
    {
        try
        {
            _=ScanCapture.ReadManifest(directory);
            session = new TwainSession(TWIdentity.CreateFromAssembly(DataGroups.Image, Assembly.GetExecutingAssembly())) { StopOnTransferError = true };
            session.TransferReady += (_, e) => e.CancelAll = stop || count >= ScanCapture.MaxPages;
            session.TransferError += (_, _) => { failed = true; stop = true; Dispatcher.BeginInvoke(() => status.Text = "تعذر إكمال المسح. الصفحات المكتملة محفوظة؛ أغلق نافذة التعريف لإرجاعها."); };
            session.DataTransferred += (_, e) =>
            {
                if (stop) return;
                try
                {
                    using var stream = e.GetNativeImageStream() ?? throw new InvalidDataException();
                    ScanCapture.SavePage(directory, count + 1, stream);
                    var captured = ++count;
                    Dispatcher.BeginInvoke(() => status.Text = $"تم حفظ {captured} صفحة. أغلق نافذة التعريف عند الانتهاء.");
                }
                catch (Exception) { failed = true; stop = true; Dispatcher.BeginInvoke(() => status.Text = "تعذر حفظ الصفحة أو تجاوزت حدود الحجم. الصفحات المكتملة محفوظة؛ قلل الدقة أو قسّم المسح إلى دفعات."); }
            };
            session.SourceDisabled += (_, _) => Dispatcher.BeginInvoke(() => Close());
            if (session.Open() != ReturnCode.Success) throw new InvalidOperationException();
            var available = session.ToList(); sources.ItemsSource = available;
            if (available.Count == 0) throw new InvalidOperationException();
            sources.SelectedIndex = 0;
            status.Text = "تظهر هنا التعريفات المتوافقة مع معمارية التطبيق (" + (Environment.Is64BitProcess ? "64" : "32") + " بت).";
            ReportState("Ready");
        }
        catch (Exception)
        {
            failed = true; scan.IsEnabled = false;
            status.Text = "لم يتوفر تعريف TWAIN متوافق. ثبّت تعريف الشركة المصنّعة المناسب، أو استخدم WIA أو استورد الناتج من برنامج السكنر.";
            ReportState("NoCompatibleSource");
        }
    }

    void ReportState(string value)
    {
        try
        {
            var temporary=Path.Combine(directory,"worker-state.partial");File.WriteAllText(temporary,value);
            File.Move(temporary,Path.Combine(directory,"worker-state.txt"),true);
        }
        catch(IOException){}catch(UnauthorizedAccessException){}
    }

    void BeginScan()
    {
        try
        {
            if (session is null || sources.SelectedItem is not DataSource source) return;
            scan.IsEnabled = sources.IsEnabled = false;
            if (source.Open() != ReturnCode.Success) throw new InvalidOperationException();
            var mechanism = source.Capabilities.ICapXferMech;
            if (mechanism.CanSet && mechanism.SetValue(XferMech.Native) != ReturnCode.Success) throw new InvalidOperationException();
            if (mechanism.GetCurrent() != XferMech.Native) throw new InvalidOperationException();
            if (source.Enable(SourceEnableMode.ShowUI, false, new WindowInteropHelper(this).Handle) != ReturnCode.Success)
                throw new InvalidOperationException();
        }
        catch (Exception)
        {
            failed = true;
            status.Text = "تعذر تشغيل تعريف السكنر. أنهِ العملية واستخدم WIA أو الاستيراد من برنامج السكنر.";
        }
    }

    async Task FinishAsync()
    {
        if (closing) return;
        closing = true;
        // Never step down inside a TWAIN event callback, nor block the WPF dispatcher.
        try { await Task.Run(() => { if (session?.State > 2) session.ForceStepDown(2); }); }
        catch (Exception) { failed = true; }
        Application.Current.Shutdown(failed ? 2 : 0);
    }
}
