using System.Security.Cryptography;
using System.Text.Json;

namespace Riyadh.Archive.Storage;

public sealed class Encryption(byte[] key)
{
    readonly byte[] _key = key.Length == 32 ? key.ToArray() : throw new ArgumentException("A 256-bit key is required.");
    public byte[] Seal(byte[] value, string purpose)
    {
        var result = new byte[value.Length + 29]; result[0] = 1;
        RandomNumberGenerator.Fill(result.AsSpan(1, 12));
        using var aes = new AesGcm(_key, 16);
        aes.Encrypt(result.AsSpan(1, 12), value, result.AsSpan(29), result.AsSpan(13, 16), System.Text.Encoding.UTF8.GetBytes(purpose));
        return result;
    }
    public byte[] Open(byte[] value, string purpose)
    {
        if (value.Length < 29 || value[0] != 1) throw new CryptographicException("Invalid encrypted envelope.");
        var result = new byte[value.Length - 29]; using var aes = new AesGcm(_key, 16);
        aes.Decrypt(value.AsSpan(1, 12), value.AsSpan(29), value.AsSpan(13, 16), result, System.Text.Encoding.UTF8.GetBytes(purpose));
        return result;
    }
    public byte[] SealObject<T>(T value, string purpose) => Seal(JsonSerializer.SerializeToUtf8Bytes(value), purpose);
    public T OpenObject<T>(byte[] value, string purpose) => JsonSerializer.Deserialize<T>(Open(value, purpose)) ?? throw new InvalidDataException("Empty payload.");
}
