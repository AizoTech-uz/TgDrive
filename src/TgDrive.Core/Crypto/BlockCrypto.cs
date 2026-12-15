using System.Buffers.Binary;
using System.Security.Cryptography;

namespace TgDrive.Core.Crypto;

public static class BlockCrypto
{
    public const int CipherBlockSize = 1 << 20;
    public const int TagSize = 16;
    public const int NonceSize = 12;
    public const int PlainBlockSize = CipherBlockSize - TagSize;
    public const int SaltSize = 16;
    public const int KeySize = 32;

    private static readonly byte[] ObjectInfo = "tgdrive/object/v1"u8.ToArray();

    public static byte[] NewSalt() => RandomNumberGenerator.GetBytes(SaltSize);

    public static byte[] DeriveObjectKey(ReadOnlySpan<byte> masterKey, ReadOnlySpan<byte> salt)
    {
        if (masterKey.Length != KeySize) throw new ArgumentException("master key must be 32 bytes");
        var key = new byte[KeySize];
        HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, key, salt, ObjectInfo);
        return key;
    }

    public static long BlockCount(long plainSize) => (plainSize + PlainBlockSize - 1) / PlainBlockSize;

    public static long CipherSize(long plainSize) => plainSize + BlockCount(plainSize) * TagSize;

    public static int PlainBlockLength(long plainSize, long blockIndex) =>
        (int)Math.Min(PlainBlockSize, plainSize - blockIndex * PlainBlockSize);

    private static void MakeNonce(long blockIndex, Span<byte> nonce)
    {
        nonce.Clear();
        BinaryPrimitives.WriteInt64BigEndian(nonce[4..], blockIndex);
    }

    public static void EncryptBlock(byte[] objectKey, ReadOnlySpan<byte> salt, long blockIndex,
        ReadOnlySpan<byte> plain, Span<byte> cipher)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        MakeNonce(blockIndex, nonce);
        using var aes = new AesGcm(objectKey, TagSize);
        aes.Encrypt(nonce, plain, cipher[..plain.Length], cipher.Slice(plain.Length, TagSize), salt);
    }

    public static int DecryptBlock(byte[] objectKey, ReadOnlySpan<byte> salt, long blockIndex,
        ReadOnlySpan<byte> cipher, Span<byte> plain)
    {
        int n = cipher.Length - TagSize;
        if (n < 0) throw new CryptographicException("encrypted block is too short");
        Span<byte> nonce = stackalloc byte[NonceSize];
        MakeNonce(blockIndex, nonce);
        using var aes = new AesGcm(objectKey, TagSize);
        aes.Decrypt(nonce, cipher[..n], cipher.Slice(n, TagSize), plain[..n], salt);
        return n;
    }
}
