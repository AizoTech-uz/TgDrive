using TgVault;

namespace TgDrive.Tests;

[TestClass]
public sealed class TgVaultTests
{
    private const string Token = "0:TEST-ONLY-NOT-A-REAL-TOKEN";

    [TestMethod]
    public void InitDataSignatureIsChecked()
    {
        var now = DateTimeOffset.UtcNow;
        var data = TelegramAuth.Sign(Token, 42, now.AddMinutes(-1));
        Assert.AreEqual(42L, TelegramAuth.ValidateAndGetUserId(data, Token, TimeSpan.FromHours(24), now));

        Assert.IsNull(TelegramAuth.ValidateAndGetUserId(data, "0:ANOTHER-TEST-TOKEN", TimeSpan.FromHours(24), now));
        Assert.IsNull(TelegramAuth.ValidateAndGetUserId(data.Replace("%22id%22%3A42", "%22id%22%3A43"), Token, TimeSpan.FromHours(24), now));
        Assert.IsNull(TelegramAuth.ValidateAndGetUserId(data, Token, TimeSpan.FromHours(24), now.AddDays(2)));
        Assert.IsNull(TelegramAuth.ValidateAndGetUserId("hash=zz&user=x", Token, TimeSpan.FromHours(24), now));
        Assert.IsNull(TelegramAuth.ValidateAndGetUserId("", Token, TimeSpan.FromHours(24), now));
    }

    [TestMethod]
    public async Task VaultVersioningAndPersistence()
    {
        var backend = new MemoryBackend();
        var store = new VaultStore(backend);
        Assert.IsNull(await store.GetAsync(default));
        Assert.AreEqual((true, 1L), await store.TrySaveAsync(0, "blob-1", default));
        Assert.AreEqual((false, 1L), await store.TrySaveAsync(0, "stale", default), "stale write refused");
        Assert.AreEqual((true, 2L), await store.TrySaveAsync(1, "blob-2", default));
        Assert.AreEqual("blob-2", backend.Doc!.Blob, "every save reaches the backend");
        await Assert.ThrowsExactlyAsync<ArgumentException>(() => store.TrySaveAsync(2, new string('x', VaultStore.MaxBlobChars + 1), default));

        backend.Fail = true;
        await Assert.ThrowsExactlyAsync<IOException>(() => store.TrySaveAsync(2, "blob-3", default));
        backend.Fail = false;
        Assert.AreEqual(2L, (await store.GetAsync(default))!.Version);

        Assert.AreEqual("blob-2", (await new VaultStore(backend).GetAsync(default))!.Blob);
    }

    private sealed class MemoryBackend : IVaultBackend
    {
        public VaultDoc? Doc;
        public bool Fail;
        public Task<VaultDoc?> LoadAsync(CancellationToken ct) => Task.FromResult(Doc);
        public Task SaveAsync(VaultDoc doc, CancellationToken ct)
        {
            if (Fail) throw new IOException("telegram down");
            Doc = doc;
            return Task.CompletedTask;
        }
    }
}
