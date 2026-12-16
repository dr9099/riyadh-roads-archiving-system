using Microsoft.Extensions.Configuration;
using Npgsql;
using Riyadh.Archive.Server;

internal static class DatabaseConfigurationChecks
{
    internal static void Run()
    {
        int passed = 0;
        void Check(bool ok, string name) { if (!ok) throw new Exception(name); passed++; Console.WriteLine("PASS " + name); }
        string Resolve(params (string, string?)[] entries) => DatabaseConfiguration.Resolve(new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(x => x.Item1, x => x.Item2)).Build());
        const string url = "postgresql://test%40user:p%40ss%3Bword%3Dx@db.example.invalid:6543/archive?sslmode=require&channel_binding=require";
        var parsed = new NpgsqlConnectionStringBuilder(Resolve(("DATABASE_URL", url)));
        Check(parsed.Host == "db.example.invalid" && parsed.Port == 6543 && parsed.Database == "archive", "Neon URL host, port and database");
        Check(parsed.Username == "test@user" && parsed.Password == "p@ss;word=x", "URL encoded credentials survive connection string quoting");
        Check(parsed.SslMode == SslMode.VerifyFull && parsed.MaxPoolSize == 10, "Neon uses verified TLS and bounded pooling");
        Check(new NpgsqlConnectionStringBuilder(Resolve(("RR_DATABASE", ""), ("POSTGRES_URL_NON_POOLING", url))).Port == 6543, "empty RR_DATABASE falls back to Neon variables");
        Check(new NpgsqlConnectionStringBuilder(Resolve(("RR_DATABASE", "Host=localhost;Database=original;Username=test"), ("DATABASE_URL", url))).Database == "original", "explicit existing configuration takes precedence");
        Check(new NpgsqlConnectionStringBuilder(Resolve(("RR_DATABASE", url.Replace("postgresql://", "postgres://")))).Password == parsed.Password, "both PostgreSQL URL schemes work in RR_DATABASE");
        var fields = new NpgsqlConnectionStringBuilder(Resolve(("PGHOST", "db.example.invalid"), ("PGDATABASE", "archive"), ("POSTGRES_USER", "test"), ("PGPASSWORD", "p;word")));
        Check(fields.Password == "p;word" && fields.SslMode == SslMode.VerifyFull, "Neon individual PG variables are supported");
        try { Resolve(("DATABASE_URL", "postgresql://secret@host/")); throw new Exception("Invalid URL accepted"); }
        catch (InvalidOperationException ex) { Check(!ex.Message.Contains("secret") && ex.InnerException is null, "malformed configuration does not disclose credentials"); }
        Console.WriteLine($"SUCCESS: {passed} database configuration checks.");
    }
}
