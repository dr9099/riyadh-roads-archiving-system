using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Media.Imaging;

namespace Riyadh.Archive.Desktop;

// The helper publishes a page only after its complete PNG has been flushed to disk.
// A crashed driver can leave a .partial file, which is never offered for attachment.
internal static class ScanCapture
{
    internal const int MaxPages = 200;
    internal const long MaxPageBytes = 64L * 1024 * 1024;
    internal const long MaxBatchBytes = 512L * 1024 * 1024;
    internal const long MaxPixels = 40_000_000;

    internal sealed record Manifest(Guid UserId,Guid DocumentId,Guid BatchId);
    internal static string CreateDirectory(Guid user,Guid document)
    {
        var path = Path.Combine(AccountDirectory(user,document),Guid.NewGuid().ToString("N"));
        InitializeDirectory(path,user,document);
        return path;
    }

    internal static string AccountDirectory(Guid user,Guid document)=>Path.Combine(ServerConnection.Root,user.ToString("N"),"ScanDrafts",document.ToString("N"));
    internal static void SaveOrder(string root,IReadOnlyList<string> pages)
    {
        if(!Directory.Exists(root))return;ValidateDirectory(root);
        var relative=pages.Select(path=>Path.GetRelativePath(root,path)).ToArray();
        if(relative.Any(path=>Path.IsPathRooted(path)||path.Split(Path.DirectorySeparatorChar).Any(part=>part=="..")))throw new InvalidDataException();
        var destination=Path.Combine(root,"order.bin");var temporary=destination+"."+Guid.NewGuid().ToString("N")+".partial";
        try
        {
            var data=DeviceKey.Transform(JsonSerializer.SerializeToUtf8Bytes(relative),true);
            using(var file=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None)){file.Write(data);file.Flush(true);}
            File.Move(temporary,destination,true);
        }
        finally{if(File.Exists(temporary))File.Delete(temporary);}
    }
    internal static IReadOnlyList<string> ApplyOrder(string root,IReadOnlyList<string> pages)
    {
        var path=Path.Combine(root,"order.bin");if(!File.Exists(path))return pages;
        var info=new FileInfo(path);if(info.Length>1024*1024||(info.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException();
        var order=JsonSerializer.Deserialize<string[]>(DeviceKey.Transform(File.ReadAllBytes(path),false))??[];
        // References only select already-validated pages; an order file cannot introduce a file.
        var index=order.Select((value,i)=>(value,i)).GroupBy(x=>x.value,StringComparer.OrdinalIgnoreCase).ToDictionary(g=>g.Key,g=>g.First().i,StringComparer.OrdinalIgnoreCase);
        return pages.OrderBy(page=>index.GetValueOrDefault(Path.GetRelativePath(root,page),int.MaxValue)).ToArray();
    }
    internal static void InitializeDirectory(string path,Guid user,Guid document)
    {
        Directory.CreateDirectory(path);ValidateDirectory(path);
        var data=DeviceKey.Transform(JsonSerializer.SerializeToUtf8Bytes(new Manifest(user,document,Guid.NewGuid())),true);
        using var file=new FileStream(Path.Combine(path,"session.bin"),FileMode.CreateNew,FileAccess.Write,FileShare.None);
        file.Write(data);file.Flush(true);
    }
    internal static Manifest ReadManifest(string directory)
    {
        ValidateDirectory(directory);var file=new FileInfo(Path.Combine(directory,"session.bin"));
        if(!file.Exists||file.Length>8192||(file.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("مسودة المسح غير صالحة.");
        return JsonSerializer.Deserialize<Manifest>(DeviceKey.Transform(File.ReadAllBytes(file.FullName),false))??throw new InvalidDataException();
    }
    internal static IEnumerable<string> Recover(Guid user,Guid document)
    {
        var root=AccountDirectory(user,document);if(!Directory.Exists(root))yield break;
        ValidateDirectory(root);
        foreach(var directory in Directory.EnumerateDirectories(root))
        {
            Manifest? manifest=null;
            try{manifest=ReadManifest(directory);}catch(Exception ex)when(ex is IOException or InvalidDataException or CryptographicException or JsonException){}
            if(manifest?.UserId==user&&manifest.DocumentId==document)yield return directory;
        }
    }
    static byte[] Scope(Manifest manifest,string filename)=>Encoding.UTF8.GetBytes($"RRScan1/{manifest.UserId:N}/{manifest.DocumentId:N}/{manifest.BatchId:N}/{filename}\n");
    internal static byte[] ReadPage(string path)
    {
        var file=new FileInfo(path);
        if(!file.Exists||file.Length>MaxPageBytes+65536||(file.Attributes&FileAttributes.ReparsePoint)!=0)throw new InvalidDataException("ملف المسح غير صالح.");
        var manifest=ReadManifest(file.DirectoryName!);var expected=Scope(manifest,file.Name);
        var plain=DeviceKey.Transform(File.ReadAllBytes(path),false);
        try
        {
            if(!plain.AsSpan().StartsWith(expected)||plain.Length-expected.Length>MaxPageBytes)throw new InvalidDataException("صفحة المسح لا تطابق المسودة.");
            return plain.AsSpan(expected.Length).ToArray();
        }
        finally{CryptographicOperations.ZeroMemory(plain);}
    }

    internal static void ValidateDirectory(string directory)
    {
        var info = new DirectoryInfo(directory);
        if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException("مجلد المسح غير صالح.");
    }

    internal static void SavePage(string directory, int number, Stream image)
    {
        ValidateDirectory(directory);
        if (number < 1 || number > MaxPages) throw new InvalidDataException("وصلت عملية المسح إلى حد 200 صفحة؛ ابدأ دفعة أخرى.");
        if (!image.CanSeek || image.Length > MaxPageBytes) throw new InvalidDataException("حجم الصفحة أكبر من الحد المسموح؛ قلل دقة المسح.");
        var decoder = BitmapDecoder.Create(image, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
        ValidateDimensions(decoder.Frames[0]);
        var destination = Path.Combine(directory, "page-" + number.ToString("D6", CultureInfo.InvariantCulture) + ".rrscan");
        var partial = destination + ".partial";
        try
        {
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                using var encoded=new MemoryStream();
                var scope=Scope(ReadManifest(directory),Path.GetFileName(destination));
                try
                {
                    var encoder = new PngBitmapEncoder();encoder.Frames.Add(decoder.Frames[0]);encoder.Save(encoded);
                    if(encoded.Length>MaxPageBytes)throw new InvalidDataException("حجم الصفحة أكبر من الحد المسموح.");
                    var plain=new byte[scope.Length+checked((int)encoded.Length)];scope.CopyTo(plain,0);encoded.GetBuffer().AsSpan(0,(int)encoded.Length).CopyTo(plain.AsSpan(scope.Length));
                    try{output.Write(DeviceKey.Transform(plain,true));}finally{CryptographicOperations.ZeroMemory(plain);}
                }
                finally{CryptographicOperations.ZeroMemory(encoded.GetBuffer());}
                var existing = Directory.EnumerateFiles(directory, "page-*.rrscan").Sum(p => new FileInfo(p).Length);
                if (existing + output.Length > MaxBatchBytes) throw new InvalidDataException("وصلت دفعة المسح إلى حد الحجم؛ ابدأ دفعة أخرى.");
                output.Flush(true);
            }
            File.Move(partial, destination);
        }
        finally { if (File.Exists(partial)) File.Delete(partial); }
    }

    internal static void ValidateDimensions(BitmapSource image)
    {
        if (image.PixelWidth < 1 || image.PixelHeight < 1 || (long)image.PixelWidth * image.PixelHeight > MaxPixels)
            throw new InvalidDataException("أبعاد الصفحة كبيرة جداً؛ قلل دقة المسح.");
    }

    internal sealed record Batch(IReadOnlyList<string> Pages,int Rejected);
    internal static Batch CompletedPages(string directory)
    {
        ValidateDirectory(directory);
        var result = new List<string>();
        var rejected=0;
        long total = 0;
        // Inspect only protocol filenames, never paths supplied by a helper or a manifest.
        for (var i = 1; i <= MaxPages; i++)
        {
            var path = Path.Combine(directory, "page-" + i.ToString("D6", CultureInfo.InvariantCulture) + ".rrscan");
            if (!File.Exists(path)) continue;
            try
            {
            var info = new FileInfo(path);
            if ((info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > MaxPageBytes+65536 || info.Length == 0)
                throw new InvalidDataException("ناتج المسح غير صالح.");
            if (total + info.Length > MaxBatchBytes) throw new InvalidDataException("تجاوز المسح حد الحجم.");
            using var stream = new MemoryStream(ReadPage(path));
            var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);
            if (decoder.Frames.Count != 1) throw new InvalidDataException("ناتج المسح غير صالح.");
            ValidateDimensions(decoder.Frames[0]);
            // Decode now so corrupt/incomplete pixels never become an accepted page.
            var stride = checked((decoder.Frames[0].PixelWidth * decoder.Frames[0].Format.BitsPerPixel + 7) / 8);
            var pixels = new byte[stride];
            for(var row=0; row<decoder.Frames[0].PixelHeight; row++)
                decoder.Frames[0].CopyPixels(new System.Windows.Int32Rect(0,row,decoder.Frames[0].PixelWidth,1),pixels,stride,0);
            result.Add(path);
            total+=info.Length;
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or NotSupportedException or ArgumentException or FormatException or CryptographicException)
            { rejected++; }
        }
        return new(result,rejected);
    }

    internal static ProcessStartInfo StartInfo(string directory)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath ?? throw new InvalidOperationException("تعذر تشغيل خدمة المسح."))
        { UseShellExecute = false, CreateNoWindow = true };
        // Also support framework-dependent launches used by development/verification.
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory,"RiyadhArchive.dll"));
        start.ArgumentList.Add("--scan-twain");
        start.ArgumentList.Add(directory);
        start.ArgumentList.Add(Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
        using var parent=Process.GetCurrentProcess();start.ArgumentList.Add(parent.StartTime.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture));
        return start;
    }

    internal static async Task<int> RunAsync(ProcessStartInfo start, CancellationToken cancellation)
    {
        using var process = Process.Start(start) ?? throw new InvalidOperationException("تعذر تشغيل خدمة المسح.");
        try { await process.WaitForExitAsync(cancellation); }
        catch (OperationCanceledException)
        {
            // Give a cooperative driver time to close; a hung driver is confined to this owned process.
            if (!process.HasExited)
            {
                try { process.CloseMainWindow(); } catch (InvalidOperationException) { }
                using var grace = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                try { await process.WaitForExitAsync(grace.Token); }
                catch (OperationCanceledException)
                {
                    if (!process.HasExited) process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
            return 3;
        }
        return process.ExitCode;
    }
}
