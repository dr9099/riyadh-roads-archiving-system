using Microsoft.Extensions.Configuration;
using Npgsql;
using Riyadh.Archive.Server;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

static class RestoreDatabaseChecks
{
    public static async Task Run(string master,Dictionary<string,string?> original,string root,Action<bool,string> check)
    {
        var name="restore_check_"+Guid.NewGuid().ToString("N");
        using(var db=new NpgsqlConnection(master)){db.Open();using var create=new NpgsqlCommand("CREATE DATABASE "+name,db);create.ExecuteNonQuery();}
        var configValues=new Dictionary<string,string?>(original){["RR_DATABASE"]=new NpgsqlConnectionStringBuilder(master){Database=name}.ToString()};
        var config=new ConfigurationBuilder().AddInMemoryCollection(configValues).Build();var database=new Database(config);var crypto=new ServerCrypto(config);
        var files=Path.Combine(root,".artifacts",name);Directory.CreateDirectory(files);
        var user=Guid.NewGuid();var document=Guid.NewGuid();var file=Guid.NewGuid();var key=RandomNumberGenerator.GetBytes(32);
        string Envelope(string scope,bool missingReference=false)
        {
            var plain=JsonSerializer.SerializeToUtf8Bytes(new Riyadh.Archive.Core.ArchiveDocument{Id=document,UserId=user,Title="بيانات اختبار خاصة",Attachments=missingReference?[new(Guid.NewGuid(),"missing.pdf","unused",1,"application/pdf",DateTimeOffset.UtcNow)]:[]});var result=new byte[plain.Length+29];result[0]=1;RandomNumberGenerator.Fill(result.AsSpan(1,12));using var aes=new AesGcm(key,16);aes.Encrypt(result.AsSpan(1,12),plain,result.AsSpan(29),result.AsSpan(13,16),Encoding.UTF8.GetBytes($"{user:N}/{scope}"));return Convert.ToBase64String(result);
        }
        try
        {
            database.Migrate();
            using(var db=database.Connect())
            {
                using(var insert=Database.Cmd(db,"INSERT INTO rr.users(id,phone,email,name,job,department,password,vault_key) VALUES(@u,'+966500009999','restore@example.invalid','fixture','fixture','fixture','fixture',@key)",("u",user),("key",crypto.Seal(key,"vault/"+user))))insert.ExecuteNonQuery();
                using(var insert=Database.Cmd(db,"INSERT INTO rr.documents VALUES(@u,@d,1,@p,'{}',now())",("u",user),("d",document),("p",Envelope($"document/{document:N}"))))insert.ExecuteNonQuery();
                using(var insert=Database.Cmd(db,"INSERT INTO rr.personal VALUES(@u,'notes',1,@p)",("u",user),("p",Envelope("personal/notes"))))insert.ExecuteNonQuery();
            }
            var directory=Path.Combine(files,user.ToString("N"));Directory.CreateDirectory(directory);var path=Path.Combine(directory,file.ToString("N"));
            using var input=new MemoryStream(RandomNumberGenerator.GetBytes(150123));var stored=await FileTransfer.Store(input,path,crypto,user,file,CancellationToken.None);
            using(var db=database.Connect())using(var insert=Database.Cmd(db,"INSERT INTO rr.files(id,owner,length,sha256,ready) VALUES(@id,@u,@l,@h,true)",("id",file),("u",user),("l",stored.Length),("h",stored.Hash)))insert.ExecuteNonQuery();
            var valid=await RestoreVerifier.Verify(database,crypto,files);
            check(valid.Success&&valid.Accounts==1&&valid.Payloads==2&&valid.Files==1&&valid.Bytes==stored.Length,"isolated restoration verifies vault key, document, personal data and file together");
            using(var db=database.Connect())using(var alter=Database.Cmd(db,"UPDATE rr.documents SET payload='corrupt' WHERE id=@d",("d",document)))alter.ExecuteNonQuery();
            var corrupt=await RestoreVerifier.Verify(database,crypto,files);
            check(!corrupt.Success&&corrupt.Failures==1&&corrupt.Examples.Single().Area=="archive-payload","restoration rejects corrupted database ciphertext without printing its contents");
            using(var db=database.Connect())using(var alter=Database.Cmd(db,"UPDATE rr.documents SET payload=@p WHERE id=@d",("p",Envelope($"document/{document:N}")),("d",document)))alter.ExecuteNonQuery();
            using(var db=database.Connect())using(var alter=Database.Cmd(db,"UPDATE rr.documents SET payload=@p WHERE id=@d",("p",Envelope($"document/{document:N}",true)),("d",document)))alter.ExecuteNonQuery();
            var missingReference=await RestoreVerifier.Verify(database,crypto,files);check(!missingReference.Success,"restoration rejects document references absent from the restored file inventory");
            using(var db=database.Connect())using(var alter=Database.Cmd(db,"UPDATE rr.documents SET payload=@p WHERE id=@d",("p",Envelope($"document/{document:N}")),("d",document)))alter.ExecuteNonQuery();
            File.Delete(path);var missing=await RestoreVerifier.Verify(database,crypto,files);
            check(!missing.Success&&missing.Examples.Any(e=>e.Area=="attachment"),"restoration cannot pass a database whose ready attachment is missing");
            input.Position=0;await FileTransfer.Store(input,path,crypto,user,file,CancellationToken.None);
            configValues["RR_MASTER_KEY"]=Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));var wrongCrypto=new ServerCrypto(new ConfigurationBuilder().AddInMemoryCollection(configValues).Build());
            var wrong=await RestoreVerifier.Verify(database,wrongCrypto,files);check(!wrong.Success&&wrong.Examples.Any(e=>e.Area=="account-key"),"restoration with an incorrect recovery key fails before acceptance");
            var repeat=await RestoreVerifier.Verify(database,crypto,files);check(repeat.Success,"read-only recovery verification leaves the valid snapshot reusable");
            await BackupRoundTrip.Run(master,original,name,files,root,check);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);NpgsqlConnection.ClearAllPools();
            using var db=new NpgsqlConnection(master);db.Open();using var drop=new NpgsqlCommand("DROP DATABASE "+name+" WITH (FORCE)",db);drop.ExecuteNonQuery();
        }
    }
}
