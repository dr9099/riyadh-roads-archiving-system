using System.Buffers.Binary;
using System.Security.Cryptography;
namespace Riyadh.Archive.Server;
public static class FileTransfer
{
    public static async Task<(long Length,string Hash)> Store(Stream input,string path,ServerCrypto crypto,Guid owner,Guid id,CancellationToken cancel)
    {
        await using var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true);await output.WriteAsync("RRF2"u8.ToArray(),cancel);var buffer=new byte[65536];var size=new byte[4];long length=0;int index=0;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        int read;while((read=await input.ReadAsync(buffer,cancel))>0)
        {
            length+=read;if(length>70*1024*1024)throw new ApiException(413,"المرفق أكبر من الحد المسموح.");hash.AppendData(buffer,0,read);var sealedChunk=crypto.Seal(buffer.AsSpan(0,read).ToArray(),$"file/{owner}/{id}/{index++}");BinaryPrimitives.WriteInt32LittleEndian(size,sealedChunk.Length);await output.WriteAsync(size,cancel);await output.WriteAsync(sealedChunk,cancel);
        }
        var end=crypto.Seal([],$"file/{owner}/{id}/{index}");BinaryPrimitives.WriteInt32LittleEndian(size,end.Length);await output.WriteAsync(size,cancel);await output.WriteAsync(end,cancel);await output.FlushAsync(cancel);output.Flush(true);return(length,Convert.ToHexString(hash.GetHashAndReset()));
    }
    public static async Task Read(string path,Stream output,ServerCrypto crypto,Guid owner,Guid id,long expectedLength,string expectedHash,CancellationToken cancel)
    {
        await using var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,true);var size=new byte[4];await input.ReadExactlyAsync(size,cancel);if(!size.AsSpan().SequenceEqual("RRF2"u8))throw new InvalidDataException();long length=0;int index=0;using var hash=IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        while(true)
        {
            await input.ReadExactlyAsync(size,cancel);int count=BinaryPrimitives.ReadInt32LittleEndian(size);if(count<28||count>65564)throw new InvalidDataException();var encrypted=new byte[count];await input.ReadExactlyAsync(encrypted,cancel);var bytes=crypto.Open(encrypted,$"file/{owner}/{id}/{index++}");
            if(bytes.Length==0)break;length+=bytes.Length;if(length>expectedLength)throw new InvalidDataException();hash.AppendData(bytes);await output.WriteAsync(bytes,cancel);
        }
        if(length!=expectedLength||input.Position!=input.Length||Convert.ToHexString(hash.GetHashAndReset())!=expectedHash)throw new InvalidDataException("فشل التحقق من سلامة المرفق.");
    }
}
