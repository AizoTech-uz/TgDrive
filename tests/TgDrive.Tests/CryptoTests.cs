using System.Security.Cryptography;
using TgDrive.Core.Crypto;
using TgDrive.Core.Storage;

namespace TgDrive.Tests;

[TestClass]
public sealed class CryptoTests
{
    [TestMethod]
    public void BlockRoundTripAndTamperDetection()
    {
        var master = KeyVault.NewMasterKey();
        var salt = BlockCrypto.NewSalt();
        var key = BlockCrypto.DeriveObjectKey(master, salt);
        var plain = RandomNumberGenerator.GetBytes(1000);
        var cipher = new byte[plain.Length + BlockCrypto.TagSize];
        BlockCrypto.EncryptBlock(key, salt, 7, plain, cipher);

        var back = new byte[plain.Length];
        Assert.AreEqual(plain.Length, BlockCrypto.DecryptBlock(key, salt, 7, cipher, back));
        CollectionAssert.AreEqual(plain, back);

        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => BlockCrypto.DecryptBlock(key, salt, 8, cipher, back));
        cipher[10] ^= 1;
        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => BlockCrypto.DecryptBlock(key, salt, 7, cipher, back));
    }

    [TestMethod]
    public void SizesAndEncryptedSource()
    {
        Assert.AreEqual(0, BlockCrypto.CipherSize(0));
        Assert.AreEqual(1 + 16, BlockCrypto.CipherSize(1));
        Assert.AreEqual(BlockCrypto.CipherBlockSize, BlockCrypto.CipherSize(BlockCrypto.PlainBlockSize));
        Assert.AreEqual(BlockCrypto.CipherBlockSize + 17, BlockCrypto.CipherSize(BlockCrypto.PlainBlockSize + 1));

        var master = KeyVault.NewMasterKey();
        var salt = BlockCrypto.NewSalt();
        var key = BlockCrypto.DeriveObjectKey(master, salt);
        var data = RandomNumberGenerator.GetBytes(BlockCrypto.PlainBlockSize * 2 + 123);
        var src = new EncryptedSource(key, salt, new MemorySource(data));
        Assert.AreEqual(3, src.BlockCount);
        var buf = new byte[BlockCrypto.CipherBlockSize];
        var outp = new byte[data.Length];
        long total = 0;
        for (long i = 0; i < src.BlockCount; i++)
        {
            int n = src.ReadBlock(i, buf);
            total += n;
            BlockCrypto.DecryptBlock(key, salt, i, buf.AsSpan(0, n), outp.AsSpan((int)(i * BlockCrypto.PlainBlockSize)));
        }
        Assert.AreEqual(src.CipherLength, total);
        CollectionAssert.AreEqual(data, outp);
    }

    [TestMethod]
    public void KeyWrapWithPassphrase()
    {
        var master = KeyVault.NewMasterKey();
        var wrap = KeyVault.Wrap(master, "correct password", iterations: 1000);
        CollectionAssert.AreEqual(master, KeyVault.Unwrap(wrap, "correct password"));
        Assert.ThrowsExactly<AuthenticationTagMismatchException>(() => KeyVault.Unwrap(wrap, "wrong password"));
    }

    [TestMethod]
    public void LocalDpapiKey()
    {
        var path = Path.Combine(Path.GetTempPath(), $"tgdrive-key-{Guid.NewGuid():N}.bin");
        try
        {
            var master = KeyVault.NewMasterKey();
            KeyVault.SaveLocal(path, master);
            Assert.IsFalse(File.ReadAllBytes(path).AsSpan().IndexOf(master) >= 0, "key must not be stored in clear");
            CollectionAssert.AreEqual(master, KeyVault.LoadLocal(path));
        }
        finally { File.Delete(path); }
    }
}
