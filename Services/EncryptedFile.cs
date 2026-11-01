using System.Security.Cryptography;
using System.Text.Json;

namespace Telexi.Services;

internal static class EncryptedFile
{
    public static void Write<T>(string path, T value, byte[] key)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(value);
        var data = new byte[28 + plain.Length];
        RandomNumberGenerator.Fill(data.AsSpan(0, 12));
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(data.AsSpan(0, 12), plain, data.AsSpan(28), data.AsSpan(12, 16));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(data);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static T Read<T>(string path, byte[] key)
    {
        var data = File.ReadAllBytes(path);
        if (data.Length < 29) throw new InvalidDataException("Encrypted data is damaged.");
        var plain = new byte[data.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(data.AsSpan(0, 12), data.AsSpan(28), data.AsSpan(12, 16), plain);
            return JsonSerializer.Deserialize<T>(plain) ?? throw new InvalidDataException("Encrypted data is damaged.");
        }
        catch (JsonException) { throw new InvalidDataException("Encrypted data is damaged."); }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }
}
