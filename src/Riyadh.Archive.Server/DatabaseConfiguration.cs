using Npgsql;

namespace Riyadh.Archive.Server;

internal static class DatabaseConfiguration
{
    internal static string Resolve(IConfiguration config)
    {
        try
        {
            foreach (var name in new[] { "RR_DATABASE", "POSTGRES_URL_NON_POOLING", "DATABASE_URL", "POSTGRES_URL" })
            {
                var value = config[name];
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase))
                    return FromUrl(value);
                return new NpgsqlConnectionStringBuilder(value).ConnectionString;
            }
            var host = config["PGHOST"];
            if (!string.IsNullOrWhiteSpace(host))
            {
                return new NpgsqlConnectionStringBuilder
                {
                    Host = host, Port = int.Parse(config["PGPORT"] ?? "5432"),
                    Database = Required(config["PGDATABASE"] ?? config["POSTGRES_DATABASE"]),
                    Username = Required(config["PGUSER"] ?? config["POSTGRES_USER"]),
                    Password = Required(config["PGPASSWORD"] ?? config["POSTGRES_PASSWORD"]),
                    SslMode = SslMode.VerifyFull, MaxPoolSize = 10, Timeout = 15
                }.ConnectionString;
            }
            throw new InvalidOperationException("Set RR_DATABASE, a Neon PostgreSQL URL, or PGHOST/PGDATABASE/PGUSER/PGPASSWORD.");
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
        {
            // Configuration errors must not include a connection URL, password, or inner exception.
            throw new InvalidOperationException("Invalid database configuration. Check the database environment variables.");
        }
    }

    static string Required(string? value) => !string.IsNullOrWhiteSpace(value) ? value : throw new ArgumentException();

    static string FromUrl(string value)
    {
        var uri = new Uri(value, UriKind.Absolute);
        var credentials = uri.UserInfo.Split(':', 2);
        if (credentials.Length != 2 || string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.Fragment)) throw new ArgumentException();
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = uri.Host, Port = uri.Port < 0 ? 5432 : uri.Port,
            Database = Required(Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'))),
            Username = Required(Uri.UnescapeDataString(credentials[0])),
            Password = Required(Uri.UnescapeDataString(credentials[1])),
            SslMode = SslMode.VerifyFull, MaxPoolSize = 10, Timeout = 15
        };
        // Neon query options (sslmode, channel_binding, etc.) are not Npgsql connection
        // string keys. VerifyFull always verifies TLS and the database hostname.
        return builder.ConnectionString;
    }
}
