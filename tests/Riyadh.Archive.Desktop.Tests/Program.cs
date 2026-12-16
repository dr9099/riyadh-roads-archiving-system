using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Riyadh.Archive.Desktop;

internal static class Program
{
    static int passed;
    [STAThread]
    static int Main(string[] args)
    {
        if(args.Length==2&&args[0]=="--verify-standalone")
        {
            var standaloneRoot=Path.GetFullPath(".artifacts/standalone-check-"+Guid.NewGuid().ToString("N"));
            var isolated=Path.Combine(standaloneRoot,"only-exe");Directory.CreateDirectory(isolated);
            var exe=Path.Combine(isolated,"RiyadhArchive.exe");File.Copy(Path.GetFullPath(args[1]),exe);
            Check(Directory.GetFiles(isolated).Length==1,"distribution starts with only the executable");
            string Verify(string name)
            {
                var report=Path.Combine(standaloneRoot,name+".json");
                var start=new ProcessStartInfo(exe){UseShellExecute=false,CreateNoWindow=true,WorkingDirectory=isolated};
                start.Environment["DOTNET_ROOT"]=Path.Combine(standaloneRoot,"no-runtime");
                start.Environment["DOTNET_ROOT_X64"]=Path.Combine(standaloneRoot,"no-runtime");
                start.Environment["DOTNET_MULTILEVEL_LOOKUP"]="0";
                start.Environment["RR_SERVER_BASE_URI"]="https://tampered.invalid";
                start.Environment["RR_LEASE_PUBLIC_KEY"]="invalid";
                start.ArgumentList.Add("--verify-standalone");start.ArgumentList.Add(report);
                using var process=Process.Start(start)!;
                if(!process.WaitForExit(60000)){process.Kill(true);throw new Exception("Standalone startup timeout.");}
                Check(process.ExitCode==0&&File.Exists(report),"standalone executable initializes without sidecar/runtime configuration: "+name);
                using var data=System.Text.Json.JsonDocument.Parse(File.ReadAllText(report));
                Check(data.RootElement.GetProperty("success").GetBoolean()&&data.RootElement.GetProperty("nativeStorage").GetBoolean()&&data.RootElement.GetProperty("embeddedNotices").GetBoolean(),"embedded configuration, licenses, and native encrypted SQLite round trip: "+name);
                return data.RootElement.GetProperty("ServerBaseUri").GetString()!;
            }
            var server=Verify("no-sidecars");
            File.WriteAllText(Path.Combine(isolated,"client-config.json"),"{\"ServerBaseUri\":\"https://tampered.invalid\",\"LeasePublicKey\":\"invalid\"}");
            Check(Verify("untrusted-sidecar")==server,"distributed configuration cannot be redirected by an external file or environment variables");
            Console.WriteLine($"PASS {passed} standalone distribution checks.");return 0;
        }
        if(args.Length==2&&args[0]=="--verify-worker")
        {
            var directory=Path.GetFullPath(".artifacts/twain-worker-"+Guid.NewGuid().ToString("N"));ScanCapture.InitializeDirectory(directory,Guid.NewGuid(),Guid.NewGuid());
            var start=new ProcessStartInfo(Path.GetFullPath(args[1])){UseShellExecute=false,CreateNoWindow=true};
            using var parent=Process.GetCurrentProcess();
            foreach(var value in new[]{"--scan-twain",directory,Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture),parent.StartTime.ToUniversalTime().Ticks.ToString(System.Globalization.CultureInfo.InvariantCulture)})start.ArgumentList.Add(value);
            using var cancellation=new CancellationTokenSource();
            var running=ScanCapture.RunAsync(start,cancellation.Token);var deadline=Stopwatch.StartNew();
            var statePath=Path.Combine(directory,"worker-state.txt");
            while(!File.Exists(statePath)&&!running.IsCompleted&&deadline.Elapsed<TimeSpan.FromSeconds(45))Thread.Sleep(50);
            var state=File.Exists(statePath)?File.ReadAllText(statePath):"Missing";
            cancellation.Cancel();var exit=running.GetAwaiter().GetResult();
            Check(state is "Ready" or "NoCompatibleSource","published single-file worker starts without account or server configuration");
            Check(exit is 0 or 2 or 3,"published worker closes without launching login or leaving a child process");
            Console.WriteLine($"PASS {passed} published worker checks; initialization={state}. No hardware scan was requested.");return 0;
        }
        if(args.Length==1&&(args[0]=="--show-scan"||args[0]=="--render-scan"))
        {
            var rootUi=Path.GetFullPath(".artifacts/scan-ui-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(rootUi);
            var user=Guid.NewGuid();var now=DateTimeOffset.UtcNow;
            var access=new Riyadh.Archive.Core.AccessPolicy(new(user,Guid.NewGuid(),Riyadh.Archive.Core.AccountRole.Employee,now,now.AddHours(3)));
            using var store=new Riyadh.Archive.Storage.ArchiveStore(Path.Combine(rootUi,"test.db"),System.Security.Cryptography.RandomNumberGenerator.GetBytes(32),access);
            var document=new Riyadh.Archive.Core.ArchiveDocument{UserId=user,Title="اختبار نافذة المسح"};store.Save(document);
            var app=new App();app.InitializeComponent();
            var window=new ScanWindow(store,document,"",access.RequireWrite);
            if(args[0]=="--render-scan")
            {
                var render=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromSeconds(1)};
                render.Tick+=(_,_)=>
                {
                    render.Stop();
                    if(window.FlowDirection!=System.Windows.FlowDirection.RightToLeft)throw new Exception("Derived scan window did not receive the Arabic window style.");
                    foreach(var size in new[]{(Width:780,Height:650),(Width:640,Height:480)})
                    {
                        window.Width=size.Width;window.Height=size.Height;window.UpdateLayout();
                        var bitmap=new RenderTargetBitmap(size.Width,size.Height,96,96,PixelFormats.Pbgra32);bitmap.Render(window);
                        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(bitmap));
                        using var output=File.Create(Path.Combine(rootUi,$"scan-{size.Width}.png"));encoder.Save(output);
                    }
                    Console.WriteLine(rootUi);app.Shutdown();
                };
                render.Start();
            }
            var timeout=new System.Windows.Threading.DispatcherTimer{Interval=TimeSpan.FromMinutes(3)};timeout.Tick+=(_,_)=>app.Shutdown();timeout.Start();
            return app.Run(window);
        }
        if(args.Length==2&&args[0]=="--fake-scanner")
        {
            using var image=Image(80,120,Colors.Blue);
            ScanCapture.SavePage(args[1],1,image);
            File.WriteAllBytes(Path.Combine(args[1],"page-000002.rrscan.partial"),[1,2,3]);
            Thread.Sleep(Timeout.Infinite);return 0;
        }
        var root=Path.GetFullPath(".artifacts/scan-checks-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(root);
        try
        {
            var complete=Path.Combine(root,"complete");ScanCapture.InitializeDirectory(complete,Guid.NewGuid(),Guid.NewGuid());
            using(var image=Image(80,120,Colors.Blue))ScanCapture.SavePage(complete,1,image);
            Check(ScanCapture.CompletedPages(complete).Pages.Count==1,"complete page validates after durable publication");
            var first=Path.Combine(complete,"page-000001.rrscan");
            Check(!File.ReadAllBytes(first).AsSpan().StartsWith(new byte[]{137,80,78,71}),"pending scan is encrypted at rest");
            Check(ScanCapture.ReadPage(first).AsSpan().StartsWith(new byte[]{137,80,78,71}),"pending scan can be recovered and decoded after reopening");
            File.WriteAllBytes(Path.Combine(complete,"page-000002.rrscan.partial"),[1,2,3]);
            File.WriteAllBytes(Path.Combine(complete,"untrusted.rrscan"),[1,2,3]);
            Check(ScanCapture.CompletedPages(complete).Pages.Count==1,"partial and unrelated files are excluded");
            Reject(()=>{using var image=Image(20,20,Colors.Red);ScanCapture.SavePage(complete,1,image);},"existing complete page cannot be overwritten");
            Check(ScanCapture.CompletedPages(complete).Pages.Count==1,"duplicate write preserves original page");
            Reject(()=>{using var image=Image(20,20,Colors.Red);ScanCapture.SavePage(complete,201,image);},"page count limit enforced");
            Reject(()=>{using var image=new MemoryStream([1,2,3]);ScanCapture.SavePage(complete,2,image);},"malformed transfer rejected before publication");
            Reject(()=>ScanCapture.ValidateDimensions(BitmapSource.Create(1,1,96,96,PixelFormats.Bgra32,null,new byte[4],4) is { } tiny ? new TransformedBitmap(tiny,new ScaleTransform(7000,7000)) : throw new Exception()),"oversized decoded dimensions rejected");
            var corrupt=Path.Combine(root,"corrupt");ScanCapture.InitializeDirectory(corrupt,Guid.NewGuid(),Guid.NewGuid());
            File.WriteAllBytes(Path.Combine(corrupt,"page-000001.rrscan"),[1,2,3]);
            Check(ScanCapture.CompletedPages(corrupt) is {Rejected:1,Pages.Count:0},"invalid complete PNG excluded");
            using(var image=Image(80,120,Colors.Blue))ScanCapture.SavePage(corrupt,2,image);
            Check(ScanCapture.CompletedPages(corrupt) is {Rejected:1,Pages.Count:1},"corrupt page does not discard valid pages in the same batch");
            File.Copy(first,Path.Combine(corrupt,"page-000003.rrscan"));
            Check(ScanCapture.CompletedPages(corrupt) is {Rejected:2,Pages.Count:1},"encrypted page cannot be replayed into another scan session");
            var oversized=Path.Combine(root,"oversized");ScanCapture.InitializeDirectory(oversized,Guid.NewGuid(),Guid.NewGuid());
            using(var file=File.Create(Path.Combine(oversized,"page-000001.rrscan")))file.SetLength(ScanCapture.MaxPageBytes+65537);
            Check(ScanCapture.CompletedPages(oversized) is {Rejected:1,Pages.Count:0},"oversized file excluded before decoding");
            File.Delete(Path.Combine(complete,"page-000002.rrscan.partial"));
            using(var image=Image(120,80,Colors.Red))ScanCapture.SavePage(complete,2,image);
            var pages=ScanCapture.CompletedPages(complete).Pages;var pdf=Path.Combine(root,"scans.pdf");PdfOutput.WriteScans(pdf,pages);
            ScanCapture.SaveOrder(root,[pages[1],pages[0]]);
            Check(ScanCapture.ApplyOrder(root,pages).SequenceEqual(new[]{pages[1],pages[0]}),"page ordering survives reopening");
            var outside=Path.GetFullPath(Path.Combine(root,"..","outside.rrscan"));
            Reject(()=>ScanCapture.SaveOrder(root,[outside]),"order cannot reference a page outside the document directory");
            File.WriteAllBytes(Path.Combine(root,"order.bin"),DeviceKey.Transform(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new[]{"../outside.rrscan"}),true));
            Check(ScanCapture.ApplyOrder(root,pages).SequenceEqual(pages),"restored order cannot introduce unvalidated files");
            var bytes=File.ReadAllBytes(pdf);var text=Encoding.Latin1.GetString(bytes);
            Check(text.StartsWith("%PDF-1.4")&&text.Contains("/Count 2")&&text.EndsWith("%%EOF\n"),"multi-page scan PDF has complete structure");
            File.WriteAllText(Path.Combine(root,"preserved.pdf"),"previous valid output");
            Reject(()=>PdfOutput.WriteScans(Path.Combine(root,"preserved.pdf"),[pages[0],Path.Combine(root,"missing.rrscan")]),"failed export does not publish a partial PDF");
            Check(File.ReadAllText(Path.Combine(root,"preserved.pdf"))=="previous valid output","existing destination survives failed export");
            Check(!Directory.EnumerateFiles(root,"*.tmp").Any(),"failed PDF temporary file is removed");
            var helper=Path.Combine(root,"helper");ScanCapture.InitializeDirectory(helper,Guid.NewGuid(),Guid.NewGuid());
            var start=new ProcessStartInfo(Environment.ProcessPath!){UseShellExecute=false,CreateNoWindow=true};
            if(Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet",StringComparison.OrdinalIgnoreCase))start.ArgumentList.Add(typeof(Program).Assembly.Location);
            start.ArgumentList.Add("--fake-scanner");start.ArgumentList.Add(helper);
            using var cancel=new CancellationTokenSource();
            var running=ScanCapture.RunAsync(start,cancel.Token);var startup=Stopwatch.StartNew();
            while(!File.Exists(Path.Combine(helper,"page-000001.rrscan"))&&!running.IsCompleted&&startup.Elapsed<TimeSpan.FromSeconds(45))Thread.Sleep(50);
            var published=File.Exists(Path.Combine(helper,"page-000001.rrscan"));
            var timer=Stopwatch.StartNew();cancel.Cancel();var exit=running.GetAwaiter().GetResult();
            if(!published)throw new Exception("Test helper failed to publish its page before cancellation; fixture startup did not complete.");
            Check(exit==3&&timer.Elapsed<TimeSpan.FromSeconds(15),"hung helper cancellation is bounded and parent survives");
            Check(ScanCapture.CompletedPages(helper).Pages.Count==1,"completed page survives forced helper termination");
            Console.WriteLine($"PASS {passed} desktop capture checks. Artifacts: {root}");return 0;
        }
        catch(Exception e){Console.Error.WriteLine(e);return 1;}
    }
    static MemoryStream Image(int width,int height,Color color)
    {
        var pixels=new byte[width*height*4];for(var i=0;i<pixels.Length;i+=4){pixels[i]=color.B;pixels[i+1]=color.G;pixels[i+2]=color.R;pixels[i+3]=255;}
        var encoder=new PngBitmapEncoder();encoder.Frames.Add(BitmapFrame.Create(BitmapSource.Create(width,height,96,96,PixelFormats.Bgra32,null,pixels,width*4)));
        var stream=new MemoryStream();encoder.Save(stream);stream.Position=0;return stream;
    }
    static void Check(bool valid,string name){if(!valid)throw new Exception(name);passed++;Console.WriteLine("PASS "+name);}
    static void Reject(Action action,string name){try{action();}catch(Exception ex) when(ex is IOException or InvalidDataException or NotSupportedException or ArgumentException or FormatException){Check(true,name);return;}throw new Exception("Expected rejection: "+name);}
}
