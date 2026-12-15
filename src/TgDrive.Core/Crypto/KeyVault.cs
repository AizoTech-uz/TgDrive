using System.Security.Cryptography;
using System.Text.Json.Serialization;

namespace TgDrive.Core.Crypto;

public sealed class KeyWrap
{
    [JsonPropertyName("kdf")] public string Kdf { get; set; } = "pbkdf2-sha256";
    [JsonPropertyName("iter")] public int Iterations { get; set; }
    [JsonPropertyName("salt")] public string Salt { get; set; } = "";
    [JsonPropertyName("nonce")] public string Nonce { get; set; } = "";
    [JsonPropertyName("data")] public string Data { get; set; } = "";
}

public static class KeyVault
{
    public const int DefaultIterations = 600_000;
    private static readonly byte[] WrapAad = "tgdrive/keywrap/v1"u8.ToArray();
    private static readonly byte[] DpapiEntropy = "tgdrive/local-key/v1"u8.ToArray();

    public static byte[] NewMasterKey() => RandomNumberGenerator.GetBytes(BlockCrypto.KeySize);

    public static KeyWrap Wrap(byte[] masterKey, string passphrase, int iterations = DefaultIterations)
    {
        if (string.IsNullOrEmpty(passphrase)) throw new ArgumentException("passphrase is empty");
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(BlockCrypto.NonceSize);
        var kek = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, iterations, HashAlgorithmName.SHA256, 32);
        var data = new byte[masterKey.Length + BlockCrypto.TagSize];
        using (var aes = new AesGcm(kek, BlockCrypto.TagSize))
            aes.Encrypt(nonce, masterKey, data.AsSpan(0, masterKey.Length), data.AsSpan(masterKey.Length), WrapAad);
        CryptographicOperations.ZeroMemory(kek);
        return new KeyWrap
        {
            Iterations = iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Data = Convert.ToBase64String(data),
        };
    }

    public static byte[] Unwrap(KeyWrap wrap, string passphrase)
    {
        if (wrap.Kdf != "pbkdf2-sha256") throw new NotSupportedException("unknown kdf " + wrap.Kdf);
        var salt = Convert.FromBase64String(wrap.Salt);
        var nonce = Convert.FromBase64String(wrap.Nonce);
        var data = Convert.FromBase64String(wrap.Data);
        var kek = Rfc2898DeriveBytes.Pbkdf2(passphrase, salt, wrap.Iterations, HashAlgorithmName.SHA256, 32);
        var key = new byte[data.Length - BlockCrypto.TagSize];
        try
        {
            using var aes = new AesGcm(kek, BlockCrypto.TagSize);
            aes.Decrypt(nonce, data.AsSpan(0, key.Length), data.AsSpan(key.Length), key, WrapAad);
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
        return key;
    }

    public static void SaveLocal(string path, byte[] masterKey)
    {
        var blob = ProtectedData.Protect(masterKey, DpapiEntropy, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(path, blob);
    }

    public static byte[] LoadLocal(string path) =>
        ProtectedData.Unprotect(File.ReadAllBytes(path), DpapiEntropy, DataProtectionScope.CurrentUser);
}
