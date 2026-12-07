using System.Runtime.InteropServices;
using System.Security.Cryptography;
namespace Riyadh.Archive.Desktop;
static class DeviceKey
{
    [StructLayout(LayoutKind.Sequential)] struct Blob { public int Length; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool CryptProtectData(ref Blob data, string? description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob result);
    [DllImport("crypt32.dll", SetLastError=true, CharSet=CharSet.Unicode)] static extern bool CryptUnprotectData(ref Blob data, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob result);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr pointer);
    public static byte[] LoadOrCreate(string path)
    {
        if (File.Exists(path)) return Transform(File.ReadAllBytes(path), false);
        var key = RandomNumberGenerator.GetBytes(32); File.WriteAllBytes(path, Transform(key, true)); return key;
    }
    internal static byte[] Transform(byte[] bytes, bool protect)
    {
        var input = new Blob { Length=bytes.Length, Data=Marshal.AllocHGlobal(bytes.Length) }; Blob output = default;
        try
        {
            Marshal.Copy(bytes,0,input.Data,bytes.Length);
            bool ok = protect ? CryptProtectData(ref input, "RiyadhArchive", IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,1,out output) : CryptUnprotectData(ref input,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,IntPtr.Zero,1,out output);
            if (!ok) throw new CryptographicException(Marshal.GetLastWin32Error());
            var result = new byte[output.Length]; Marshal.Copy(output.Data,result,0,result.Length); return result;
        }
        finally { Marshal.FreeHGlobal(input.Data); if (output.Data!=IntPtr.Zero) LocalFree(output.Data); }
    }
}
