using Microsoft.Data.Sqlite;
using Riyadh.Archive.Core;
using System.Security.Cryptography;
using System.Text.Json;

namespace Riyadh.Archive.Storage;

public sealed partial class ArchiveStore : IDisposable
{
    readonly SqliteConnection _db;
    readonly Encryption _crypto;
    readonly AccessPolicy _access;
    public Guid UserId => _access.Lease.UserId;
    string Scope(string kind, Guid id) => $"{UserId:N}/{kind}/{id:N}";
    public ArchiveStore(string path, byte[] key, AccessPolicy access)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _access = access; _crypto = new(key);
        _db = new(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadWriteCreate, Pooling = false }.ToString());
        _db.Open();
        Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;");
        Execute("""
            CREATE TABLE IF NOT EXISTS documents(id TEXT NOT NULL, user_id TEXT NOT NULL, revision INTEGER NOT NULL, payload BLOB NOT NULL, PRIMARY KEY(user_id,id));
            CREATE TABLE IF NOT EXISTS history(id TEXT PRIMARY KEY, user_id TEXT NOT NULL, document_id TEXT NOT NULL, payload BLOB NOT NULL, previous BLOB);
            CREATE INDEX IF NOT EXISTS ix_history_user ON history(user_id,document_id);
            CREATE TABLE IF NOT EXISTS history_sync(user_id TEXT NOT NULL,id TEXT NOT NULL,PRIMARY KEY(user_id,id));
            CREATE TABLE IF NOT EXISTS history_cursor(user_id TEXT PRIMARY KEY,sequence INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS outbox(id TEXT PRIMARY KEY, user_id TEXT NOT NULL, document_id TEXT NOT NULL, revision INTEGER NOT NULL, payload BLOB NOT NULL);
            CREATE TABLE IF NOT EXISTS attachments(id TEXT NOT NULL, user_id TEXT NOT NULL, document_id TEXT NOT NULL, payload BLOB NOT NULL, PRIMARY KEY(user_id,id));
            CREATE TABLE IF NOT EXISTS personal(user_id TEXT NOT NULL, name TEXT NOT NULL, payload BLOB NOT NULL, PRIMARY KEY(user_id,name));
            CREATE TABLE IF NOT EXISTS sync_state(user_id TEXT NOT NULL,document_id TEXT NOT NULL,server_revision INTEGER NOT NULL,PRIMARY KEY(user_id,document_id));
            CREATE TABLE IF NOT EXISTS document_cursor(user_id TEXT PRIMARY KEY,sequence INTEGER NOT NULL);
            CREATE TABLE IF NOT EXISTS personal_sync(user_id TEXT NOT NULL,name TEXT NOT NULL,local_rev INTEGER NOT NULL DEFAULT 0,uploaded_rev INTEGER NOT NULL DEFAULT 0,server_rev INTEGER NOT NULL DEFAULT 0,operation TEXT,payload BLOB,operation_rev INTEGER,PRIMARY KEY(user_id,name));
            CREATE TABLE IF NOT EXISTS personal_history(id TEXT PRIMARY KEY,user_id TEXT NOT NULL,name TEXT NOT NULL,payload BLOB NOT NULL);
            INSERT OR IGNORE INTO personal_sync(user_id,name,local_rev) SELECT user_id,name,1 FROM personal WHERE name IN ('notes','preferences','avatar');
            PRAGMA user_version=1;
            """);
        using var schema=Command("SELECT count(*) FROM pragma_table_info('outbox') WHERE name='sending'");
        if(Convert.ToInt64(schema.ExecuteScalar())==0)Execute("ALTER TABLE outbox ADD COLUMN sending INTEGER NOT NULL DEFAULT 0;");
    }
    void Execute(string sql) { using var cmd = _db.CreateCommand(); cmd.CommandText = sql; cmd.ExecuteNonQuery(); }
    SqliteCommand Command(string sql, params (string, object?)[] parameters)
    {
        var cmd = _db.CreateCommand(); cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return cmd;
    }
    public List<ArchiveDocument> ListDocuments()
    {
        _access.RequireUser(UserId);
        using var cmd = Command("SELECT id,payload FROM documents WHERE user_id=$u", ("$u", UserId.ToString()));
        using var reader = cmd.ExecuteReader(); var list = new List<ArchiveDocument>();
        while (reader.Read()) list.Add(_crypto.OpenObject<ArchiveDocument>((byte[])reader[1], Scope("document", Guid.Parse(reader.GetString(0)))));
        return list.OrderByDescending(x => x.UpdatedUtc).ToList();
    }
    public ArchiveDocument? Find(Guid id)
    {
        _access.RequireUser(UserId);
        using var cmd = Command("SELECT payload FROM documents WHERE user_id=$u AND id=$id", ("$u", UserId.ToString()), ("$id", id.ToString()));
        return cmd.ExecuteScalar() is byte[] bytes ? _crypto.OpenObject<ArchiveDocument>(bytes, Scope("document", id)) : null;
    }
    public void Save(ArchiveDocument document, bool finalize = false, string reason = "")
    {
        _access.RequireUser(document.UserId);
        _access.RequireWrite();
        LayoutRules.Validate(document.Layout);
        TemplateRules.ValidateDocument(document,finalize);
        if(document.Template!=null)document.SchemaVersion=3;
        if(document.Layout.Blocks.Count>0||document.Layout.FontFamily!="Segoe UI"||document.Layout.FontSize!=12)document.SchemaVersion=Math.Max(document.SchemaVersion,2);
        if(document.SchemaVersion is <1 or >3)throw new InvalidDataException("صيغة المستند تحتاج إصداراً أحدث من التطبيق.");
        var previous = Find(document.Id);
        if(previous!=null&&JsonSerializer.Serialize(previous.Template)!=JsonSerializer.Serialize(document.Template))throw new InvalidOperationException("قالب المستند الأساسي محفوظ معه؛ تعديل إعدادات الشركة يخص المستندات الجديدة فقط.");
        if (previous is not null && document.Revision != previous.Revision) throw new InvalidOperationException("تغير المستند منذ فتحه. أعد فتح أحدث نسخة قبل الحفظ.");
        if (previous?.State == DocumentState.Saved && string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("أدخل سبب تعديل المستند المحفوظ نهائياً قبل بدء التعديل.");
        if (previous is not null) document.CreatedUtc = previous.CreatedUtc;
        var oldRevision = document.Revision; var oldState = document.State; var oldTime = document.UpdatedUtc;
        document.Revision = (previous?.Revision ?? 0) + 1;
        document.UpdatedUtc = DateTimeOffset.UtcNow;
        if (finalize) document.State = DocumentState.Saved;
        using var tx = _db.BeginTransaction();
        try
        {
            var encryptedDocument=_crypto.Seal(SerializeForSync(document),Scope("document",document.Id));
            using var cmd = Command("INSERT INTO documents VALUES($id,$u,$r,$p) ON CONFLICT(user_id,id) DO UPDATE SET revision=excluded.revision,payload=excluded.payload WHERE documents.revision=$expected",
                ("$id", document.Id.ToString()), ("$u", UserId.ToString()), ("$r", document.Revision), ("$expected", oldRevision), ("$p", encryptedDocument));
            cmd.Transaction = tx;
            if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("تغير المستند أثناء الحفظ. أعد فتحه قبل المحاولة.");
            var audit = new AuditEntry(Guid.NewGuid(), UserId, document.Id, finalize ? "حفظ نهائي" : previous is null ? "إنشاء مسودة" : "حفظ تلقائي", reason, document.UpdatedUtc, document.Revision);
            using var history = Command("INSERT INTO history VALUES($id,$u,$d,$p,$old)", ("$id", audit.Id.ToString()), ("$u", UserId.ToString()), ("$d", document.Id.ToString()),
                ("$p", _crypto.SealObject(audit, Scope("audit", audit.Id))), ("$old", previous is null ? null : _crypto.SealObject(previous, Scope("history", audit.Id))));
            history.Transaction = tx; history.ExecuteNonQuery();
            var operation = new OutboxEntry(Guid.NewGuid(), UserId, document.Id, document.Revision, "Upsert", document.UpdatedUtc);
            using(var compact=Command("DELETE FROM outbox WHERE user_id=$u AND document_id=$d AND sending=0",("$u",UserId.ToString()),("$d",document.Id.ToString()))){compact.Transaction=tx;compact.ExecuteNonQuery();}
            using var queue = Command("INSERT INTO outbox(id,user_id,document_id,revision,payload) VALUES($id,$u,$d,$r,$p)", ("$id", operation.Id.ToString()), ("$u", UserId.ToString()), ("$d", document.Id.ToString()), ("$r", document.Revision),
                ("$p", encryptedDocument));
            queue.Transaction = tx; queue.ExecuteNonQuery(); tx.Commit();
        }
        catch { document.Revision = oldRevision; document.State = oldState; document.UpdatedUtc = oldTime; throw; }
    }
    public List<AuditEntry> History(Guid documentId)
    {
        _access.RequireUser(UserId); var rows = new List<AuditEntry>();
        using var cmd = Command("SELECT id,payload FROM history WHERE user_id=$u AND document_id=$d", ("$u", UserId.ToString()), ("$d", documentId.ToString()));
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) rows.Add(_crypto.OpenObject<AuditEntry>((byte[])reader[1], Scope("audit", Guid.Parse(reader.GetString(0)))));
        return rows.OrderByDescending(x => x.AtUtc).ThenByDescending(x => x.Revision).ToList();
    }
    public ArchiveDocument? PreviousRevision(Guid auditId)
    {
        _access.RequireUser(UserId);
        using var cmd = Command("SELECT previous FROM history WHERE user_id=$u AND id=$id", ("$u", UserId.ToString()), ("$id", auditId.ToString()));
        return cmd.ExecuteScalar() is byte[] bytes ? _crypto.OpenObject<ArchiveDocument>(bytes, Scope("history", auditId)) : null;
    }
    public int PendingCount()
    {
        using var cmd = Command("SELECT count(*) FROM outbox WHERE user_id=$u", ("$u", UserId.ToString())); return Convert.ToInt32(cmd.ExecuteScalar());
    }
    public Attachment Import(ArchiveDocument document, string path, string reason = "")
    {
        _access.RequireWrite(); _access.RequireUser(document.UserId);
        var length = new FileInfo(path).Length;
        if (length == 0 || length > 64 * 1024 * 1024) throw new InvalidDataException("حجم المرفق المقبول في هذه النسخة بين 1 بايت و64 ميجابايت.");
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length == 0 || bytes.Length > 64 * 1024 * 1024) throw new InvalidDataException("حجم المرفق المقبول في هذه النسخة بين 1 بايت و64 ميجابايت.");
        var extension = Path.GetExtension(path).ToLowerInvariant();
        bool valid = extension switch
        {
            ".pdf" => bytes.AsSpan().StartsWith("%PDF-"u8),
            ".png" => bytes.AsSpan().StartsWith(new byte[] {137,80,78,71,13,10,26,10}),
            ".jpg" or ".jpeg" => bytes.AsSpan().StartsWith(new byte[] {255,216,255}),
            ".tif" or ".tiff" => bytes.AsSpan().StartsWith(new byte[] {73,73,42,0}) || bytes.AsSpan().StartsWith(new byte[] {77,77,0,42}),
            _ => false
        };
        if (!valid) throw new InvalidDataException("الملف غير مدعوم أو لا يتطابق محتواه مع نوعه. استخدم PDF أو PNG أو JPEG أو TIFF.");
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        if (document.Attachments.Any(x => x.Sha256 == hash)) throw new InvalidOperationException("هذا المرفق موجود بالفعل في السند.");
        var item = new Attachment(Guid.NewGuid(), Path.GetFileName(path), hash, bytes.Length, extension == ".pdf" ? "application/pdf" : "image/" + extension.TrimStart('.'), DateTimeOffset.UtcNow);
        using var cmd = Command("INSERT INTO attachments VALUES($id,$u,$d,$p)", ("$id", item.Id.ToString()), ("$u", UserId.ToString()), ("$d", document.Id.ToString()), ("$p", _crypto.Seal(bytes, Scope("attachment", item.Id))));
        cmd.ExecuteNonQuery(); document.Attachments.Add(item);
        try { Save(document, reason: reason); }
        catch
        {
            document.Attachments.Remove(item);
            using var cleanup = Command("DELETE FROM attachments WHERE user_id=$u AND id=$id", ("$u", UserId.ToString()), ("$id", item.Id.ToString())); cleanup.ExecuteNonQuery(); throw;
        }
        return item;
    }
    public byte[] ReadAttachment(Guid documentId, Attachment item)
    {
        _access.RequireUser(UserId);
        if (Find(documentId)?.Attachments.Any(x => x.Id == item.Id && x.Sha256 == item.Sha256) != true) throw new UnauthorizedAccessException();
        using var cmd = Command("SELECT payload FROM attachments WHERE user_id=$u AND id=$id AND document_id=$d", ("$u", UserId.ToString()), ("$id", item.Id.ToString()), ("$d", documentId.ToString()));
        var bytes = _crypto.Open((byte[])(cmd.ExecuteScalar() ?? throw new FileNotFoundException()), Scope("attachment", item.Id));
        if (Convert.ToHexString(SHA256.HashData(bytes)) != item.Sha256) throw new InvalidDataException("فشل التحقق من سلامة المرفق.");
        return bytes;
    }
    public T ReadPersonal<T>(string name, T fallback)
    {
        _access.RequireUser(UserId); using var cmd = Command("SELECT payload FROM personal WHERE user_id=$u AND name=$n", ("$u", UserId.ToString()), ("$n", name));
        return cmd.ExecuteScalar() is byte[] bytes ? _crypto.OpenObject<T>(bytes, $"{UserId:N}/personal/{name}") : fallback;
    }
    public void WritePersonal<T>(string name, T value)
    {
        _access.RequireWrite(); _access.RequireUser(UserId);
        using var tx=_db.BeginTransaction();
        using var cmd = Command("INSERT INTO personal VALUES($u,$n,$p) ON CONFLICT(user_id,name) DO UPDATE SET payload=excluded.payload", ("$u", UserId.ToString()), ("$n", name), ("$p", _crypto.SealObject(value, $"{UserId:N}/personal/{name}")));
        cmd.Transaction=tx;cmd.ExecuteNonQuery();MarkPersonalChanged(name,tx);tx.Commit();
    }
    public BackupPayload Snapshot()
    {
        _access.RequireWrite(); var documents = ListDocuments();
        var files = documents.SelectMany(d => d.Attachments.Select(a => new BackupAttachment(d.Id, a.Id, ReadAttachment(d.Id,a)))).ToList();
        return new(1, UserId, DateTimeOffset.UtcNow, documents, files, ReadPersonal("preferences", new UserPreferences()), ReadPersonal<List<PersonalNote>>("notes", []));
    }
    public List<RestoreCandidate> PreviewRestore(BackupPayload backup)
    {
        _access.RequireWrite(); if (backup.Schema != 1 || backup.UserId != UserId) throw new UnauthorizedAccessException("النسخة لا تخص هذا الحساب أو إصدارها غير مدعوم.");
        return backup.Documents.Select(d =>
        {
            var existing = Find(d.Id);
            var equal = existing is not null && JsonSerializer.Serialize(existing) == JsonSerializer.Serialize(d);
            return new RestoreCandidate(d, existing is null ? "جديد" : equal ? "موجود مطابق" : "تعارض — يحتاج مراجعة");
        }).ToList();
    }
    public int RestoreNewOnly(BackupPayload backup)
    {
        var candidates = PreviewRestore(backup); int count = 0;
        foreach (var candidate in candidates.Where(x => x.Disposition == "جديد"))
        {
            var d = candidate.Document;
            ValidateRestoredDocument(d);
            foreach (var a in d.Attachments)
            {
                var f = backup.Attachments.Single(x => x.DocumentId == d.Id && x.Id == a.Id);
                ValidateRestoredAttachment(a,f.Bytes);
            }
        }
        using var tx = _db.BeginTransaction();
        foreach (var candidate in candidates.Where(x => x.Disposition == "جديد"))
        {
            var d = candidate.Document;
            if (d.UserId != UserId) throw new UnauthorizedAccessException();
            foreach (var a in d.Attachments)
            {
                var f = backup.Attachments.Single(x => x.DocumentId == d.Id && x.Id == a.Id);
                ValidateRestoredAttachment(a,f.Bytes);
                using var file = Command("INSERT INTO attachments VALUES($id,$u,$d,$p)", ("$id", a.Id.ToString()), ("$u", UserId.ToString()), ("$d", d.Id.ToString()), ("$p", _crypto.Seal(f.Bytes, Scope("attachment", a.Id)))); file.Transaction = tx; file.ExecuteNonQuery();
            }
            var payload=_crypto.Seal(SerializeForSync(d),Scope("document",d.Id));
            using var cmd = Command("INSERT INTO documents VALUES($id,$u,$r,$p)", ("$id", d.Id.ToString()), ("$u", UserId.ToString()), ("$r", d.Revision), ("$p", payload)); cmd.Transaction = tx; cmd.ExecuteNonQuery();
            var opId = Guid.NewGuid(); using var queue = Command("INSERT INTO outbox(id,user_id,document_id,revision,payload) VALUES($id,$u,$d,$r,$p)", ("$id", opId.ToString()), ("$u", UserId.ToString()), ("$d", d.Id.ToString()), ("$r", d.Revision), ("$p", payload)); queue.Transaction = tx; queue.ExecuteNonQuery(); count++;
        }
        tx.Commit(); return count;
    }
    public void Dispose() { _db.Dispose(); }
}

public sealed record BackupAttachment(Guid DocumentId, Guid Id, byte[] Bytes);
public sealed record BackupPayload(int Schema, Guid UserId, DateTimeOffset CreatedUtc, List<ArchiveDocument> Documents, List<BackupAttachment> Attachments, UserPreferences Preferences, List<PersonalNote> Notes,byte[]? Avatar=null,Guid[]? HistoryIds=null);

public static class BackupFile
{
    public static void Write(string path, BackupPayload backup, string password)
    {
        if (password.Length < 12) throw new ArgumentException("استخدم عبارة حماية من 12 حرفاً على الأقل للنسخة الاحتياطية.");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, 600_000, HashAlgorithmName.SHA256, 32);
        try
        {
            var encrypted = new Encryption(key).SealObject(backup, "Riyadh.Archive.Backup.v1");
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try { using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { stream.Write("RRBK1"u8); stream.Write(salt); stream.Write(encrypted); stream.Flush(true); } File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    public static BackupPayload Read(string path, string password)
    {
        var bytes = File.ReadAllBytes(path);
        if (bytes.Length < 50 || !bytes.AsSpan(0,5).SequenceEqual("RRBK1"u8)) throw new InvalidDataException("صيغة النسخة غير صالحة.");
        var key = Rfc2898DeriveBytes.Pbkdf2(password, bytes.AsSpan(5,16), 600_000, HashAlgorithmName.SHA256,32);
        try { return new Encryption(key).OpenObject<BackupPayload>(bytes[21..], "Riyadh.Archive.Backup.v1"); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}
