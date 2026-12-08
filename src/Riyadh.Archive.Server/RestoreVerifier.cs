using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

namespace Riyadh.Archive.Server;

public sealed record RestoreIssue(string Area, Guid Id);
public sealed record RestoreReport(bool Success, long Accounts, long Payloads, long Files, long Bytes, long Failures, List<RestoreIssue> Examples);

public static class RestoreVerifier
{
    public static async Task<RestoreReport> Verify(Database database, ServerCrypto crypto, string fileRoot, CancellationToken cancel = default)
    {
        using var db = database.Connect();
        if (!db.Database.StartsWith("restore_check_", StringComparison.Ordinal))
            throw new InvalidOperationException("Verification requires an isolated restore_check_ database.");
        using var transaction = db.BeginTransaction(IsolationLevel.RepeatableRead);
        using (var readOnly = Database.Cmd(db, "SET TRANSACTION READ ONLY")) readOnly.ExecuteNonQuery();
        using var references = database.Connect();
        using var referenceTransaction = references.BeginTransaction(IsolationLevel.RepeatableRead);
        using (var readOnly = Database.Cmd(references, "SET TRANSACTION READ ONLY")) readOnly.ExecuteNonQuery();
        long accounts = 0, payloads = 0, files = 0, bytes = 0, failures = 0;
        var examples = new List<RestoreIssue>();
        void Failed(string area, Guid id) { failures++; if (examples.Count < 100) examples.Add(new(area, id)); }
        using (var query = Database.Cmd(db, "SELECT id,vault_key FROM rr.users"))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                accounts++; var id = reader.GetGuid(0);
                try { var key = crypto.Open((byte[])reader[1], "vault/" + id); try { if (key.Length != 32) throw new CryptographicException(); } finally { CryptographicOperations.ZeroMemory(key); } }
                catch (CryptographicException) { Failed("account-key", id); }
            }
        // One payload at a time, with the same AAD used by the desktop. No contents enter the report.
        const string payloadQuery = """
            SELECT p.user_id,p.id,p.scope,p.payload,u.vault_key FROM (
              SELECT user_id,id,'document/'||replace(id::text,'-','') AS scope,payload FROM rr.documents
              UNION ALL SELECT user_id,id,'document/'||replace(id::text,'-',''),payload FROM rr.document_versions
              UNION ALL SELECT user_id,user_id,'personal/'||name,payload FROM rr.personal
              UNION ALL SELECT user_id,user_id,'personal/'||name,payload FROM rr.personal_versions
              UNION ALL SELECT user_id,id,'audit/'||replace(id::text,'-',''),audit_payload FROM rr.private_history
              UNION ALL SELECT user_id,id,'history/'||replace(id::text,'-',''),previous_payload FROM rr.private_history WHERE previous_payload IS NOT NULL
            ) p LEFT JOIN rr.users u ON p.user_id=u.id
            """;
        using (var query = Database.Cmd(db, payloadQuery))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                cancel.ThrowIfCancellationRequested(); payloads++; var id = reader.GetGuid(1);
                try
                {
                    if(reader.IsDBNull(4))throw new InvalidDataException();
                    var key = crypto.Open((byte[])reader[4], "vault/" + reader.GetGuid(0));
                    try
                    {
                        var text = reader.GetString(3); if (text.Length > 8 * 1024 * 1024) throw new InvalidDataException();
                        var envelope = Convert.FromBase64String(text);
                        if (envelope.Length < 29 || envelope[0] != 1) throw new InvalidDataException();
                        var plain = new byte[envelope.Length - 29];
                        try
                        {
                            using var aes = new AesGcm(key, 16);
                            aes.Decrypt(envelope.AsSpan(1, 12), envelope.AsSpan(29), envelope.AsSpan(13, 16), plain,
                                Encoding.UTF8.GetBytes($"{reader.GetGuid(0):N}/{reader.GetString(2)}"));
                            using var json = JsonDocument.Parse(plain);
                            var scope=reader.GetString(2);
                            if(scope.StartsWith("document/",StringComparison.Ordinal)||scope.StartsWith("history/",StringComparison.Ordinal))
                            {
                                var restored=JsonSerializer.Deserialize<Riyadh.Archive.Core.ArchiveDocument>(plain)??throw new InvalidDataException();
                                if(restored.UserId!=reader.GetGuid(0)||scope.StartsWith("document/",StringComparison.Ordinal)&&restored.Id!=id)throw new InvalidDataException();
                                Riyadh.Archive.Core.LayoutRules.Validate(restored.Layout);Riyadh.Archive.Core.TemplateRules.ValidateDocument(restored);
                                if(restored.Attachments==null||restored.SchemaVersion is <1 or >3)throw new InvalidDataException();
                                foreach(var attachment in restored.Attachments)
                                {
                                    using var reference=Database.Cmd(references,"SELECT count(*) FROM rr.files WHERE id=@id AND owner=@u AND ready=true",("id",attachment.Id),("u",restored.UserId));
                                    if(Convert.ToInt64(reference.ExecuteScalar())!=1)throw new InvalidDataException();
                                }
                            }
                        }
                        finally { CryptographicOperations.ZeroMemory(plain); }
                    }
                    finally { CryptographicOperations.ZeroMemory(key); }
                }
                catch (Exception error) when (error is CryptographicException or FormatException or InvalidDataException or JsonException) { Failed("archive-payload", id); }
            }
        using (var query = Database.Cmd(db, "SELECT id,body FROM rr.chat"))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                payloads++; var id = reader.GetGuid(0);
                try { var plain = crypto.Open((byte[])reader[1], "chat/" + id); try { using var json = JsonDocument.Parse(plain); } finally { CryptographicOperations.ZeroMemory(plain); } }
                catch (Exception error) when (error is CryptographicException or JsonException) { Failed("chat-payload", id); }
            }
        var root = Path.GetFullPath(fileRoot);
        using (var query = Database.Cmd(db, "SELECT id,owner,length,sha256 FROM rr.files WHERE ready=true"))
        using (var reader = query.ExecuteReader())
            while (reader.Read())
            {
                cancel.ThrowIfCancellationRequested(); files++; var id = reader.GetGuid(0); var owner = reader.GetGuid(1); var length = reader.GetInt64(2);
                try
                {
                    if (await CloudFiles.Verify(database, crypto, id, owner, length, reader.GetString(3), cancel)) { bytes += length; continue; }
                    if (!Directory.Exists(root) || (File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Restored file root is unavailable.");
                    var directory = Path.Combine(root, owner.ToString("N")); var path = Path.Combine(directory, id.ToString("N"));
                    if (length is <=0 or >70 * 1024 * 1024 || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0 || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException();
                    await FileTransfer.Read(path, Stream.Null, crypto, owner, id, length, reader.GetString(3), cancel); bytes += length;
                }
                catch (Exception error) when (error is IOException or InvalidDataException or CryptographicException or UnauthorizedAccessException) { Failed("attachment", id); }
            }
        transaction.Commit();
        referenceTransaction.Commit();
        return new(failures == 0, accounts, payloads, files, bytes, failures, examples);
    }

    public static async Task<int> Run()
    {
        try
        {
            var config = new ConfigurationBuilder().AddEnvironmentVariables().Build();
            var connection = new NpgsqlConnectionStringBuilder(config["RR_VERIFY_DATABASE"] ?? config["RR_DATABASE"] ?? throw new InvalidOperationException());
            if(config["RR_VERIFY_DATABASE_NAME"] is string name)connection.Database=name;
            if(connection.Database?.StartsWith("restore_check_",StringComparison.Ordinal)!=true)throw new InvalidOperationException();
            config["RR_DATABASE"] = connection.ConnectionString;
            var root = config["RR_VERIFY_FILE_ROOT"] ?? (config["RR_FILE_STORAGE"] == "postgres" ? Path.GetTempPath() : throw new InvalidOperationException());
            var result = await Verify(new Database(config), new ServerCrypto(config), root);
            Console.WriteLine(JsonSerializer.Serialize(result)); return result.Success ? 0 : 2;
        }
        catch { Console.Error.WriteLine("Restore verification failed. Check the isolated database, restored file root, and original protected keys. No production migration was run."); return 2; }
    }
}
