using System.Text.Json.Serialization;

namespace TgVault;

public sealed record VaultDoc(
    [property: JsonPropertyName("version")] long Version,
    [property: JsonPropertyName("blob")] string Blob,
    [property: JsonPropertyName("updated")] DateTimeOffset Updated);

public interface IVaultBackend
{
    Task<VaultDoc?> LoadAsync(CancellationToken ct);
    Task SaveAsync(VaultDoc doc, CancellationToken ct);
}

public sealed class VaultStore(IVaultBackend backend)
{
    public const int MaxBlobChars = 1_000_000;
    private readonly SemaphoreSlim _lock = new(1, 1);
    private VaultDoc? _doc;
    private bool _loaded;

    public async Task<VaultDoc?> GetAsync(CancellationToken ct)
    {
        await _lock.WaitAsync(ct);
        try { return await EnsureLoadedAsync(ct); }
        finally { _lock.Release(); }
    }

    public async Task<(bool Ok, long Version)> TrySaveAsync(long expectedVersion, string blob, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(blob) || blob.Length > MaxBlobChars) throw new ArgumentException("bad vault size");
        await _lock.WaitAsync(ct);
        try
        {
            var cur = await EnsureLoadedAsync(ct);
            long curVersion = cur?.Version ?? 0;
            if (curVersion != expectedVersion) return (false, curVersion);
            var doc = new VaultDoc(curVersion + 1, blob, DateTimeOffset.UtcNow);
            await backend.SaveAsync(doc, ct);
            _doc = doc;
            return (true, doc.Version);
        }
        finally { _lock.Release(); }
    }

    private async Task<VaultDoc?> EnsureLoadedAsync(CancellationToken ct)
    {
        if (!_loaded)
        {
            _doc = await backend.LoadAsync(ct);
            _loaded = true;
        }
        return _doc;
    }
}
