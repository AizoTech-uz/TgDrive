namespace TgDrive.Core.Storage;

public interface IObjectStore
{
    Task<string> UploadAsync(string name, ICipherSource source, IProgress<long>? progress, CancellationToken ct);

    Task<byte[]> ReadBlockAsync(string location, long blockIndex, CancellationToken ct);

    Task DeleteAsync(IReadOnlyCollection<string> locations, CancellationToken ct);

    Task<string?> GetManifestAsync(CancellationToken ct);

    Task SetManifestAsync(string manifestJson, CancellationToken ct);
}
