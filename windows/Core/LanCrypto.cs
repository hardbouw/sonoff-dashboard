using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SonoffDashboard;

/// Stock firmware's LAN messages: AES-128-CBC with PKCS#7 padding, key = MD5(devicekey).
public static class LanCrypto
{
    static Aes Cipher(string deviceKey)
    {
        var aes = Aes.Create();
        aes.Key = MD5.HashData(Encoding.UTF8.GetBytes(deviceKey));
        return aes;
    }

    public static JsonObject Decrypt(string data, string iv, string deviceKey)
    {
        using var aes = Cipher(deviceKey);
        return Json.Parse(Encoding.UTF8.GetString(aes.DecryptCbc(Convert.FromBase64String(data), Convert.FromBase64String(iv))));
    }

    public static (string Data, string Iv) Encrypt(JsonObject payload, string deviceKey, byte[]? iv = null)
    {
        using var aes = Cipher(deviceKey);
        iv ??= RandomNumberGenerator.GetBytes(16);
        return (Convert.ToBase64String(aes.EncryptCbc(Encoding.UTF8.GetBytes(payload.ToJsonString()), iv)), Convert.ToBase64String(iv));
    }
}
