using Riyadh.Archive.Core;

namespace Riyadh.Archive.Server;

// A bounded, process-local diagnostic window, not a replacement for durable audit logs.
// Never store exception messages, request paths, bodies, headers, or user-provided values.
public sealed class SupportJournal
{
    public const int Capacity = 200;
    private readonly object gate = new();
    private readonly Queue<SupportIncident> entries = new();
    private long sequence;
    public DateTimeOffset StartedUtc { get; } = DateTimeOffset.UtcNow;

    public SupportIncident Record(Exception error)
    {
        var category = error switch
        {
            Npgsql.NpgsqlException => "database",
            IOException or UnauthorizedAccessException => "storage",
            HttpRequestException => "external-service",
            _ => "application"
        };
        lock (gate)
        {
            var entry = new SupportIncident(++sequence, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow, category);
            entries.Enqueue(entry);
            while (entries.Count > Capacity) entries.Dequeue();
            return entry;
        }
    }

    public SupportIncident[] Read(long before = long.MaxValue, string? trace = null)
    {
        lock (gate) return entries.Reverse().Where(x => x.Sequence < before && (string.IsNullOrEmpty(trace) || x.Trace == trace)).Take(50).ToArray();
    }
}

public sealed record SupportIncident(long Sequence, string Trace, DateTimeOffset AtUtc, string Category);

public static class SupportEndpoints
{
    public static void Map(WebApplication app, string prefix, Database database, IdentityService identity, SupportJournal journal)
    {
        app.MapGet(prefix + "/support/incidents", (HttpContext context) =>
        {
            identity.Require(context, AccountRole.Owner);
            var before = long.TryParse(context.Request.Query["before"], out var value) && value > 0 ? value : long.MaxValue;
            var trace = context.Request.Query["trace"].ToString();
            if (trace.Length > 32) throw new ApiException(400, "معرّف التتبع غير صالح.");
            return new { journal.StartedUtc, capacity = SupportJournal.Capacity, entries = journal.Read(before, trace) };
        });
        app.MapGet(prefix + "/users/{id:guid}/support", (Guid id, HttpContext context) =>
        {
            identity.Require(context, AccountRole.Owner);
            using var db = database.Connect();
            using var query = Database.Cmd(db, """
                SELECT u.approval,u.disabled,u.rotate,
                  (SELECT count(*) FROM rr.sessions s WHERE s.user_id=u.id AND s.expires>now()),
                  (SELECT max(verified) FROM rr.leases l WHERE l.user_id=u.id),
                  (SELECT max(expires) FROM rr.leases l WHERE l.user_id=u.id AND l.expires>now())
                FROM rr.users u WHERE u.id=@id AND u.role<>2
                """, ("id", id));
            using var reader = query.ExecuteReader();
            if (!reader.Read()) throw new ApiException(404, "الحساب غير موجود.");
            return new { approval = reader.GetInt32(0), disabled = reader.GetBoolean(1), mustChangePassword = reader.GetBoolean(2),
                activeSessions = reader.GetInt64(3), lastLeaseVerifiedUtc = reader.IsDBNull(4) ? (DateTime?)null : reader.GetDateTime(4),
                leaseExpiresUtc = reader.IsDBNull(5) ? (DateTime?)null : reader.GetDateTime(5) };
        });
        app.MapPost(prefix + "/users/{id:guid}/revoke-sessions", (Guid id, HttpContext context) =>
        {
            var owner = identity.Require(context, AccountRole.Owner);
            using var db = database.Connect(); using var transaction = db.BeginTransaction();
            // Serialize with login; keep the outstanding offline lease to prevent two writers.
            using (var account = Database.Cmd(db, "SELECT id FROM rr.users WHERE id=@id AND role<>2 FOR UPDATE", ("id", id)))
                if (account.ExecuteScalar() is null) throw new ApiException(404, "الحساب غير موجود.");
            using var revoke = Database.Cmd(db, "DELETE FROM rr.sessions WHERE user_id=@id", ("id", id));
            var revoked = revoke.ExecuteNonQuery();
            Database.Audit(db, owner.Id, "support_sessions_revoked", id);
            transaction.Commit();
            return new { revoked };
        });
    }
}
