using System.Text.Json;

namespace TgVault;

public sealed class FileVaultBackend(string path) : IVaultBackend
{
    public Task<VaultDoc?> LoadAsync(CancellationToken ct) =>
        Task.FromResult(File.Exists(path) ? JsonSerializer.Deserialize<VaultDoc>(File.ReadAllText(path)) : null);

    public Task SaveAsync(VaultDoc doc, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(doc));
        File.Move(tmp, path, overwrite: true);
        return Task.CompletedTask;
    }
}
