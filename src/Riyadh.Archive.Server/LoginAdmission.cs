using System.Net;
using Npgsql;

namespace Riyadh.Archive.Server;

internal sealed class LoginAdmission(Database database, ServerCrypto crypto, ILogger<LoginAdmission> logger) : BackgroundService
{
    internal const int NetworkLimit = 120;
    internal const int IdentityLimit = 8;
    internal const int WindowSeconds = 60;
    const short Network = 0, Account = 1, UnknownIdentity = 2;
    readonly SemaphoreSlim admissionSlots = new(12);

    internal async Task AdmitAsync(string identity, HttpContext context)
    {
        var cancellation = context.RequestAborted;
        // Queue bursts before opening connections so dozens of logins cannot exhaust the shared DB pool.
        await admissionSlots.WaitAsync(cancellation);
        try
        {
            await using var db = await database.ConnectAsync(cancellation);
            var source = NetworkKey(context.Connection.RemoteIpAddress);
            await RequirePermit(db, Network, source, NetworkLimit, context);

            // The same account bucket applies to its phone and email, including across replicas.
            await using var lookup = Database.Cmd(db, "SELECT id FROM rr.users WHERE role<>2 AND (lower(email)=@identity OR phone=@identity)", ("identity", identity));
            if (await lookup.ExecuteScalarAsync(cancellation) is Guid user)
                await RequirePermit(db, Account, user.ToString("N"), IdentityLimit, context);
            else
                await RequirePermit(db, UnknownIdentity, identity, IdentityLimit, context);
        }
        finally { admissionSlots.Release(); }
    }

    static string NetworkKey(IPAddress? address)
    {
        if (address is null) return "unknown";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        var bytes = address.GetAddressBytes();
        return Convert.ToHexString(bytes.AsSpan(0, 8));
    }

    async Task RequirePermit(NpgsqlConnection db, short kind, string value, int limit, HttpContext context)
    {
        await using var command = Database.Cmd(db, """
            INSERT INTO rr.login_admission AS current_bucket(kind,bucket,attempts,expires_at)
            VALUES(@kind,@key,1,statement_timestamp()+make_interval(secs => @seconds))
            ON CONFLICT(kind,bucket) DO UPDATE SET
                attempts = CASE WHEN current_bucket.expires_at <= statement_timestamp() THEN 1 ELSE current_bucket.attempts+1 END,
                expires_at = CASE WHEN current_bucket.expires_at <= statement_timestamp() THEN excluded.expires_at ELSE current_bucket.expires_at END
            WHERE current_bucket.expires_at <= statement_timestamp() OR current_bucket.attempts < @limit
            RETURNING attempts;
            """, ("kind", kind), ("key", crypto.LoginBucket(kind, value)), ("seconds", WindowSeconds), ("limit", limit));
        if (await command.ExecuteScalarAsync(context.RequestAborted) is not null) return;

        context.Response.Headers.RetryAfter = WindowSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        throw new ApiException(429, "تعددت محاولات تسجيل الدخول. انتظر دقيقة ثم حاول مجدداً.");
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await PurgeExpired(stoppingToken); }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException)
            {
                logger.LogWarning("Expired login admission rows could not be cleaned. The scheduled cleanup will retry.");
            }
        }
    }

    internal async Task<int> PurgeExpired(CancellationToken cancellation)
    {
        await using var db = await database.ConnectAsync(cancellation);
        await using var command = Database.Cmd(db, """
            WITH expired AS (
                SELECT kind,bucket FROM rr.login_admission WHERE expires_at < now()
                ORDER BY expires_at LIMIT 2000 FOR UPDATE SKIP LOCKED
            )
            DELETE FROM rr.login_admission AS target USING expired
            WHERE target.kind=expired.kind AND target.bucket=expired.bucket;
            """);
        return await command.ExecuteNonQueryAsync(cancellation);
    }
}
