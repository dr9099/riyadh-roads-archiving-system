using System.Security.Cryptography;
using System.Text.Json;
using Riyadh.Archive.Core;
using Riyadh.Archive.Storage;

namespace Riyadh.Archive.Desktop;

internal static class StandaloneVerifier
{
    internal static int Run(string report)
    {
        var directory = Path.Combine(Path.GetTempPath(), "RiyadhStandalone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            if (!ClientConfiguration.IsEmbedded) throw new InvalidDataException("Configuration was not embedded.");
            var config = ClientConfiguration.Connection();
            var user = Guid.NewGuid(); var now = DateTimeOffset.UtcNow;
            var access = new AccessPolicy(new(user, Guid.NewGuid(), AccountRole.Employee, now, now.AddHours(3)));
            var key = RandomNumberGenerator.GetBytes(32);
            var path = Path.Combine(directory, "archive.db");
            var document = new ArchiveDocument { UserId = user, Title = "standalone verification" };
            using (var store = new ArchiveStore(path, key, access)) store.Save(document);
            using (var store = new ArchiveStore(path, key, access))
                if (store.Find(document.Id)?.Title != document.Title) throw new InvalidDataException("Native storage verification failed.");
            if (!EmbeddedNotices.Text.Contains("NTwain") || !EmbeddedNotices.Text.Contains("MIT")) throw new InvalidDataException("Notices were not embedded.");
            File.WriteAllText(report, JsonSerializer.Serialize(new { success = true, embeddedConfiguration = true, config.ServerBaseUri, nativeStorage = true, embeddedNotices = true }));
            return 0;
        }
        catch
        {
            File.WriteAllText(report, "{\"success\":false}"); return 2;
        }
        finally { Directory.Delete(directory, true); }
    }
}
