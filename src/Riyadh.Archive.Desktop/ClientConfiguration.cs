using System.Security.Cryptography;
using System.Text.Json;

namespace Riyadh.Archive.Desktop;

// Only public connection/OAuth client settings belong here. Never embed server keys.
internal static class ClientConfiguration
{
    internal const string ResourceName = "Riyadh.ClientConfiguration.json";
    internal static bool IsEmbedded => typeof(ClientConfiguration).Assembly.GetManifestResourceNames().Contains(ResourceName);
    internal static JsonDocument Read()
    {
        using var embedded = typeof(ClientConfiguration).Assembly.GetManifestResourceStream(ResourceName);
        if (embedded != null) return JsonDocument.Parse(embedded);
#if DEBUG
        // Development builds retain local configuration, but a distributed Release never reads it.
        var file = Path.Combine(AppContext.BaseDirectory, "client-config.json");
        if (File.Exists(file)) return JsonDocument.Parse(File.ReadAllText(file));
        return JsonDocument.Parse(JsonSerializer.Serialize(new ConnectionSettings(
            Environment.GetEnvironmentVariable("RR_SERVER_BASE_URI") ?? "",
            Environment.GetEnvironmentVariable("RR_LEASE_PUBLIC_KEY") ?? "")));
#else
        throw new InvalidOperationException("حزمة التطبيق غير مكتملة. اطلب النسخة المعتمدة من مسؤول النظام.");
#endif
    }
    internal static ConnectionSettings Connection()
    {
        using var document = Read();
        var settings = document.RootElement.Deserialize<ConnectionSettings>(new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidDataException("إعداد اتصال التطبيق غير صالح.");
        Validate(settings);
        return settings;
    }
    internal static void Validate(ConnectionSettings settings)
    {
        if (!Uri.TryCreate(settings.ServerBaseUri, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo))
            throw new InvalidDataException("عنوان خادم التطبيق غير صالح.");
        bool local = false;
#if DEBUG
        local = uri.IsLoopback;
#endif
        if (uri.Scheme != "https" && !local) throw new InvalidDataException("يتطلب النظام اتصالاً مشفراً مع الشركة.");
        using var signer = ECDsa.Create();
        var bytes = Convert.FromBase64String(settings.LeasePublicKey);
        signer.ImportSubjectPublicKeyInfo(bytes, out var read);
        if (read != bytes.Length || signer.KeySize != 256) throw new InvalidDataException("مفتاح التحقق من هوية السيرفر غير صالح.");
    }
}
