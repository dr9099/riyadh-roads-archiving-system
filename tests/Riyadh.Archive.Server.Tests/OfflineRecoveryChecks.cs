using Microsoft.Extensions.Configuration;
using Riyadh.Archive.Server;
using System.Security.Cryptography;

static class OfflineRecoveryChecks
{
    public static async Task Run(string root)
    {
        var directory=Path.Combine(root,".artifacts","recovery-files-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(directory);
        using var signing=ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var settings=new Dictionary<string,string?>{{"RR_MASTER_KEY",Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))},{"RR_LEASE_PRIVATE_KEY",Convert.ToBase64String(signing.ExportPkcs8PrivateKey())}};
        var crypto=new ServerCrypto(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        var owner=Guid.NewGuid();var id=Guid.NewGuid();var path=Path.Combine(directory,"encrypted-file");var input=RandomNumberGenerator.GetBytes(196789);int passed=0;
        void Check(bool ok,string label){if(!ok)throw new Exception("FAIL "+label);passed++;Console.WriteLine("PASS "+label);}
        async Task Reject(Func<Task> action,string label){try{await action();}catch(Exception error)when(error is CryptographicException or IOException or InvalidDataException){Check(true,label);return;}throw new Exception("FAIL "+label);}
        using var source=new MemoryStream(input);var stored=await FileTransfer.Store(source,path,crypto,owner,id,CancellationToken.None);
        using var output=new MemoryStream();await FileTransfer.Read(path,output,crypto,owner,id,stored.Length,stored.Hash,CancellationToken.None);
        Check(output.ToArray().SequenceEqual(input),"restored multi-chunk attachment decrypts with exact digest and length");
        await FileTransfer.Read(path,Stream.Null,crypto,owner,id,stored.Length,stored.Hash,CancellationToken.None);Check(true,"recovery verifier discards attachment plaintext instead of exporting it");
        await Reject(()=>FileTransfer.Read(path,Stream.Null,crypto,Guid.NewGuid(),id,stored.Length,stored.Hash,CancellationToken.None),"recovery detects attachment owner substitution");
        await Reject(()=>FileTransfer.Read(path,Stream.Null,crypto,owner,id,stored.Length,"WRONG",CancellationToken.None),"recovery detects digest mismatch");
        var original=File.ReadAllBytes(path);var altered=original.ToArray();altered[30]^=1;File.WriteAllBytes(path,altered);
        await Reject(()=>FileTransfer.Read(path,Stream.Null,crypto,owner,id,stored.Length,stored.Hash,CancellationToken.None),"recovery detects corrupted encrypted file chunk");
        File.WriteAllBytes(path,original[..^10]);await Reject(()=>FileTransfer.Read(path,Stream.Null,crypto,owner,id,stored.Length,stored.Hash,CancellationToken.None),"recovery detects truncated authenticated end marker");
        File.WriteAllBytes(path,original.Concat(new byte[]{1}).ToArray());await Reject(()=>FileTransfer.Read(path,Stream.Null,crypto,owner,id,stored.Length,stored.Hash,CancellationToken.None),"recovery rejects appended bytes after authenticated end marker");
        File.WriteAllBytes(path,original);settings["RR_MASTER_KEY"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));var wrong=new ServerCrypto(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
        await Reject(()=>FileTransfer.Read(path,Stream.Null,wrong,owner,id,stored.Length,stored.Hash,CancellationToken.None),"recovery fails closed with wrong master key");
        File.Delete(path);await Reject(()=>FileTransfer.Read(path,Stream.Null,crypto,owner,id,stored.Length,stored.Hash,CancellationToken.None),"recovery detects a missing attachment");
        Console.WriteLine($"SUCCESS: {passed} offline recovery checks.");
    }
}
