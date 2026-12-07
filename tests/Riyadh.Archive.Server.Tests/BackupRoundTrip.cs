using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Riyadh.Archive.Server;

static class BackupRoundTrip
{
    public static async Task Run(string master,Dictionary<string,string?> source,string sourceDatabase,string fileRoot,string root,Action<bool,string> check)
    {
        var restic=Environment.GetEnvironmentVariable("RR_TEST_RESTIC");if(string.IsNullOrWhiteSpace(restic))return;
        var work=Path.Combine(root,".artifacts","backup-roundtrip-"+Guid.NewGuid().ToString("N"));var stage=Path.Combine(work,"stage");Directory.CreateDirectory(stage);
        var repository=Path.Combine(work,"repository");var restored=Path.Combine(work,"restored");
        var password=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));var pg=new NpgsqlConnectionStringBuilder(master);
        async Task<string> RunTool(string tool,IEnumerable<string> arguments,bool isRestic=false)
        {
            var info=new ProcessStartInfo(tool){WorkingDirectory=stage,UseShellExecute=false,CreateNoWindow=true,RedirectStandardOutput=true,RedirectStandardError=true};
            foreach(var arg in arguments)info.ArgumentList.Add(arg);
            info.Environment["PGHOST"]=pg.Host;info.Environment["PGPORT"]=pg.Port.ToString(CultureInfo.InvariantCulture);info.Environment["PGUSER"]=pg.Username;info.Environment["PGPASSWORD"]=pg.Password;
            if(isRestic){info.Environment["RESTIC_PASSWORD"]=password;info.Environment["RESTIC_REPOSITORY"]=repository;info.Environment["RESTIC_CACHE_DIR"]=Path.Combine(work,"cache");}
            using var process=Process.Start(info)!;var output=process.StandardOutput.ReadToEndAsync();var errors=process.StandardError.ReadToEndAsync();await process.WaitForExitAsync();
            var result=await output;var error=await errors;
            if(process.ExitCode!=0)throw new InvalidOperationException(Path.GetFileName(tool)+" failed during the synthetic backup drill (exit "+process.ExitCode+"). "+error);
            return result;
        }
        await RunTool(Path.Combine(root,".tools/pgsql/bin/pg_dump.exe"),["-Fc","-f",Path.Combine(stage,"archive.dump"),"-d",sourceDatabase]);
        foreach(var file in Directory.EnumerateFiles(fileRoot,"*",SearchOption.AllDirectories))
        {var destination=Path.Combine(stage,"files",Path.GetRelativePath(fileRoot,file));Directory.CreateDirectory(Path.GetDirectoryName(destination)!);File.Copy(file,destination);}
        await RunTool(restic,["init"],true);
        await RunTool(restic,["backup",".","--tag","riyadh-archive","--host","synthetic-drill","--time",DateTime.Now.AddDays(-40).ToString("yyyy-MM-dd HH:mm:ss",CultureInfo.InvariantCulture)],true);
        await RunTool(restic,["backup",".","--tag","riyadh-archive","--host","synthetic-drill"],true);
        await RunTool(restic,["check","--read-data"],true);
        await RunTool(restic,["forget","--tag","riyadh-archive","--host","synthetic-drill","--group-by","host,tags","--keep-within","30d","--prune"],true);
        using var snapshots=JsonDocument.Parse(await RunTool(restic,["snapshots","--json"],true));
        check(snapshots.RootElement.GetArrayLength()==1,"real restic retention removes a forty-day-old snapshot and keeps the current daily backup");
        await RunTool(restic,["restore","latest","--target",restored],true);
        var dump=Directory.EnumerateFiles(restored,"archive.dump",SearchOption.AllDirectories).Single();var restoredFiles=Path.Combine(Path.GetDirectoryName(dump)!,"files");
        var restoredDatabase="restore_check_"+Guid.NewGuid().ToString("N");
        using(var db=new NpgsqlConnection(master)){db.Open();using var create=new NpgsqlCommand("CREATE DATABASE "+restoredDatabase,db);create.ExecuteNonQuery();}
        try
        {
            await RunTool(Path.Combine(root,".tools/pgsql/bin/pg_restore.exe"),["--exit-on-error","-d",restoredDatabase,dump]);
            var values=new Dictionary<string,string?>(source){["RR_DATABASE"]=new NpgsqlConnectionStringBuilder(master){Database=restoredDatabase}.ToString()};
            var config=new ConfigurationBuilder().AddInMemoryCollection(values).Build();
            var result=await RestoreVerifier.Verify(new Database(config),new ServerCrypto(config),restoredFiles);
            check(result.Success&&result.Files>0&&result.Payloads>0,"pg_dump, encrypted restic backup, restore, pg_restore and full payload/file verification succeed together");
            File.WriteAllText(Path.Combine(root,".artifacts","backup-roundtrip-report.json"),JsonSerializer.Serialize(new{verifiedUtc=DateTimeOffset.UtcNow,synthetic=true,localRepository=true,independentHost=false,restic=Path.GetFileName(restic),retentionDays=30,remainingSnapshots=snapshots.RootElement.GetArrayLength(),result},new JsonSerializerOptions{WriteIndented=true}));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();using var db=new NpgsqlConnection(master);db.Open();using var drop=new NpgsqlCommand("DROP DATABASE "+restoredDatabase+" WITH (FORCE)",db);drop.ExecuteNonQuery();
        }
    }
}
