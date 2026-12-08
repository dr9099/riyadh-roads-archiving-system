using System.Security.Cryptography;
using Npgsql;
using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

// Durable, encrypted PostgreSQL chunks; no instance-local files or sticky sessions.
public static class CloudFiles
{
    public const int ChunkSize = 1024 * 1024;
    public const long MaxLength = 70L * ChunkSize;
    public sealed record StartUpload(long Length, string Sha256);
    static string Purpose(Guid owner, Guid upload, int part) => $"cloud-file/{owner:N}/{upload:N}/{part}";

    public static void Map(WebApplication app, Database database, IdentityService identity, ServerCrypto crypto, bool enabled)
    {
        Principal Require(HttpContext c)
        {
            var p = identity.Require(c, AccountRole.Employee, AccountRole.Administrator);
            using var db = database.Connect();
            if (p.Role == AccountRole.Employee) identity.RequireLease(p, db);
            return p;
        }
        app.MapGet("/api/files/transport", (HttpContext c) =>
        {
            Require(c); return Results.Ok(new { chunked = enabled, chunkSize = ChunkSize });
        });
        if (!enabled) return;
        // Large JSON uses the same bounded, encrypted staging transport. Dispatch is restricted
        // to fixed, authenticated PUT handlers; their validation and authorization run unchanged.
        app.MapPost("/api/files/uploads/{upload:guid}/dispatch/{kind}", async (Guid upload, string kind, HttpContext c) =>
        {
            var p = Require(c);
            var path = kind switch { "personal" => "/api/personal", "history" => "/api/history", "document" => "/api/sync/document", _ => throw new ApiException(400, "نوع الطلب غير صالح.") };
            using var body = new MemoryStream();
            using (var db = database.Connect())
            using (var tx = db.BeginTransaction())
            {
                long length; string expected;
                using (var query = Database.Cmd(db, "SELECT length,sha256 FROM rr.file_uploads WHERE id=@id AND owner=@u AND NOT ready AND expires>now() FOR UPDATE", ("id", upload), ("u", p.Id)))
                using (var r = query.ExecuteReader())
                {
                    if (!r.Read()) throw new ApiException(404, "عملية النقل غير موجودة أو انتهت.");
                    length = r.GetInt64(0); expected = r.GetString(1);
                }
                if (length > 12 * ChunkSize) throw new ApiException(413, "بيانات الطلب أكبر من الحد المسموح.");
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int index = 0;
                using (var query = Database.Cmd(db, "SELECT part,payload FROM rr.file_upload_chunks WHERE upload_id=@id ORDER BY part", ("id", upload)))
                using (var r = query.ExecuteReader())
                    while (r.Read())
                    {
                        if (r.GetInt32(0) != index) throw new ApiException(400, "أجزاء الطلب غير مكتملة.");
                        var plain = crypto.Open((byte[])r[1], Purpose(p.Id, upload, index++));
                        hash.AppendData(plain); body.Write(plain);
                        if (body.Length > length) throw new ApiException(400, "حجم الطلب غير مطابق.");
                    }
                if (body.Length != length || Convert.ToHexString(hash.GetHashAndReset()) != expected) throw new ApiException(400, "فشل التحقق من سلامة الطلب.");
                using var remove = Database.Cmd(db, "DELETE FROM rr.file_uploads WHERE id=@id", ("id", upload)); remove.ExecuteNonQuery();
                tx.Commit();
            }
            var endpoint = ((IEndpointRouteBuilder)app).DataSources.SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
                .Single(e => e.RoutePattern.RawText == path && e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods.Contains("PUT"));
            body.Position = 0;
            c.Request.Body = body; c.Request.ContentType = "application/json"; c.Request.ContentLength = body.Length;
            c.Request.Method = "PUT"; c.Request.Path = path; c.SetEndpoint(endpoint);
            await endpoint.RequestDelegate!(c);
        });
        app.MapPost("/api/files/{file:guid}/uploads", (Guid file, StartUpload input, HttpContext c) =>
        {
            var p = Require(c);
            if (file == Guid.Empty || input.Length is <= 0 or > MaxLength || input.Sha256 is null ||
                !System.Text.RegularExpressions.Regex.IsMatch(input.Sha256, "^[A-Fa-f0-9]{64}$"))
                throw new ApiException(400, "بيانات المرفق غير صالحة.");
            using var db = database.Connect(); using var tx = db.BeginTransaction();
            using (var gate = Database.Cmd(db, "SELECT pg_advisory_xact_lock(hashtext(@key))", ("key", "uploads/" + p.Id))) gate.ExecuteNonQuery();
            using (var clean = Database.Cmd(db, "DELETE FROM rr.file_uploads WHERE owner=@u AND NOT ready AND expires<now()", ("u", p.Id))) clean.ExecuteNonQuery();
            using (var count = Database.Cmd(db, "SELECT count(*) FROM rr.file_uploads WHERE owner=@u AND NOT ready", ("u", p.Id)))
                if (Convert.ToInt64(count.ExecuteScalar()) >= 3) throw new ApiException(429, "توجد عمليات رفع غير مكتملة. أعد المحاولة لاحقاً.");
            var upload = Guid.NewGuid();
            using (var insert = Database.Cmd(db, "INSERT INTO rr.file_uploads(id,owner,file_id,length,sha256) VALUES(@id,@u,@f,@l,@h)",
                ("id", upload), ("u", p.Id), ("f", file), ("l", input.Length), ("h", input.Sha256.ToUpperInvariant()))) insert.ExecuteNonQuery();
            tx.Commit(); return Results.Ok(new { uploadId = upload });
        });
        app.MapPut("/api/files/uploads/{upload:guid}/{part:int}", async (Guid upload, int part, HttpContext c) =>
        {
            var p = Require(c);
            if (part is < 0 or >= 70) throw new ApiException(400, "رقم الجزء غير صالح.");
            // Read at most one chunk plus one byte, including requests without Content-Length.
            var buffer = new byte[ChunkSize + 1]; var used = 0;
            while (used < buffer.Length)
            {
                var n = await c.Request.Body.ReadAsync(buffer.AsMemory(used), c.RequestAborted);
                if (n == 0) break; used += n;
            }
            if (used > ChunkSize) throw new ApiException(413, "الجزء أكبر من الحد المسموح.");
            using var db = database.Connect(); using var tx = db.BeginTransaction();
            using var query = Database.Cmd(db, "SELECT length FROM rr.file_uploads WHERE id=@id AND owner=@u AND NOT ready AND expires>now() FOR UPDATE", ("id", upload), ("u", p.Id));
            var value = query.ExecuteScalar(); if (value is null) throw new ApiException(404, "عملية الرفع غير موجودة أو انتهت.");
            var expected = (int)Math.Min(ChunkSize, Convert.ToInt64(value) - (long)part * ChunkSize);
            if (expected <= 0 || used != expected) throw new ApiException(400, "حجم الجزء غير مطابق.");
            var encrypted = crypto.Seal(buffer.AsSpan(0, used).ToArray(), Purpose(p.Id, upload, part));
            using var put = Database.Cmd(db, "INSERT INTO rr.file_upload_chunks VALUES(@id,@part,@body) ON CONFLICT(upload_id,part) DO UPDATE SET payload=excluded.payload", ("id", upload), ("part", part), ("body", encrypted));
            put.ExecuteNonQuery(); tx.Commit(); return Results.NoContent();
        });
        app.MapPost("/api/files/uploads/{upload:guid}/complete", (Guid upload, HttpContext c) =>
        {
            var p = Require(c); using var db = database.Connect(); using var tx = db.BeginTransaction();
            Guid file; long length; string expected; bool ready;
            using (var query = Database.Cmd(db, "SELECT file_id,length,sha256,ready FROM rr.file_uploads WHERE id=@id AND owner=@u AND (ready OR expires>now()) FOR UPDATE", ("id", upload), ("u", p.Id)))
            using (var r = query.ExecuteReader())
            {
                if (!r.Read()) throw new ApiException(404, "عملية الرفع غير موجودة أو انتهت.");
                file = r.GetGuid(0); length = r.GetInt64(1); expected = r.GetString(2); ready = r.GetBoolean(3);
            }
            if (ready) { tx.Commit(); return Results.Ok(new { id = file, hash = expected, length }); }
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int count = 0; long total = 0;
            using (var query = Database.Cmd(db, "SELECT part,payload FROM rr.file_upload_chunks WHERE upload_id=@id ORDER BY part", ("id", upload)))
            using (var r = query.ExecuteReader())
                while (r.Read())
                {
                    if (r.GetInt32(0) != count) throw new ApiException(409, "لم يكتمل رفع المرفق.");
                    var plain = crypto.Open((byte[])r[1], Purpose(p.Id, upload, count++));
                    digest.AppendData(plain); total += plain.Length;
                }
            if (total != length || Convert.ToHexString(digest.GetHashAndReset()) != expected)
                throw new ApiException(400, "لم تكتمل الأجزاء أو فشل التحقق من سلامة المرفق.");
            using (var gate = Database.Cmd(db, "SELECT pg_advisory_xact_lock(hashtext(@id))", ("id", "file/" + file))) gate.ExecuteNonQuery();
            using (var existing = Database.Cmd(db, "SELECT owner,sha256 FROM rr.files WHERE id=@id FOR UPDATE", ("id", file)))
            using (var r = existing.ExecuteReader())
                if (r.Read() && (r.GetGuid(0) != p.Id || r.GetString(1) != expected)) throw new ApiException(409, "معرف مرفق مستخدم لمحتوى آخر.");
            using (var put = Database.Cmd(db, "INSERT INTO rr.files(id,owner,sha256,length,ready) VALUES(@id,@u,@h,@l,true) ON CONFLICT(id) DO UPDATE SET ready=true", ("id", file), ("u", p.Id), ("h", expected), ("l", length))) put.ExecuteNonQuery();
            using (var map = Database.Cmd(db, "INSERT INTO rr.cloud_files VALUES(@f,@id) ON CONFLICT(file_id) DO NOTHING", ("f", file), ("id", upload)))
            {
                if (map.ExecuteNonQuery() == 1)
                {
                    using var done = Database.Cmd(db, "UPDATE rr.file_uploads SET ready=true WHERE id=@id", ("id", upload)); done.ExecuteNonQuery();
                }
                else { using var remove = Database.Cmd(db, "DELETE FROM rr.file_uploads WHERE id=@id", ("id", upload)); remove.ExecuteNonQuery(); }
            }
            tx.Commit(); return Results.Ok(new { id = file, hash = expected, length });
        });
        app.MapDelete("/api/files/uploads/{upload:guid}", (Guid upload, HttpContext c) =>
        {
            var p = Require(c); using var db = database.Connect();
            using var remove = Database.Cmd(db, "DELETE FROM rr.file_uploads WHERE id=@id AND owner=@u AND NOT ready", ("id", upload), ("u", p.Id));
            remove.ExecuteNonQuery(); return Results.NoContent();
        });
    }

    public static IResult? Download(Database database, ServerCrypto crypto, Guid file, Guid owner, long length, string hash, CancellationToken cancel)
    {
        using var db = database.Connect();
        using var query = Database.Cmd(db, "SELECT upload_id FROM rr.cloud_files WHERE file_id=@id", ("id", file));
        if (query.ExecuteScalar() is not Guid upload) return null;
        return Results.Stream(output => Read(database, crypto, upload, owner, length, hash, output, cancel), "application/octet-stream");
    }

    public static async Task<bool> Verify(Database database, ServerCrypto crypto, Guid file, Guid owner, long length, string hash, CancellationToken cancel)
    {
        using var db = database.Connect();
        using (var table = Database.Cmd(db, "SELECT to_regclass('rr.cloud_files') IS NOT NULL"))
            if (table.ExecuteScalar() is not true) return false;
        using var query = Database.Cmd(db, "SELECT upload_id FROM rr.cloud_files WHERE file_id=@id", ("id", file));
        if (query.ExecuteScalar() is not Guid upload) return false;
        await Read(database, crypto, upload, owner, length, hash, Stream.Null, cancel);
        return true;
    }

    static async Task Read(Database database, ServerCrypto crypto, Guid upload, Guid owner, long length, string hash, Stream output, CancellationToken cancel)
    {
            using var connection = database.Connect();
            using var cmd = Database.Cmd(connection, "SELECT part,payload FROM rr.file_upload_chunks WHERE upload_id=@id ORDER BY part", ("id", upload));
            using var r = await cmd.ExecuteReaderAsync(cancel);
            using var digest = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int index = 0; long total = 0;
            while (await r.ReadAsync(cancel))
            {
                if (r.GetInt32(0) != index) throw new InvalidDataException("Missing file chunk.");
                var plain = crypto.Open((byte[])r[1], Purpose(owner, upload, index++));
                digest.AppendData(plain); total += plain.Length;
                await output.WriteAsync(plain, cancel);
            }
            if (total != length || Convert.ToHexString(digest.GetHashAndReset()) != hash) throw new InvalidDataException("File integrity failed.");
    }
}
