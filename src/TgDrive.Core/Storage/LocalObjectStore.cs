using TgDrive.Core.Crypto;

namespace TgDrive.Core.Storage;

public sealed class LocalObjectStore : IObjectStore
{
    private readonly string _dir;
    private int _uploads, _blockReads, _deletes;

    public LocalObjectStore(string dir)
    {
        _dir = dir;
        Directory.CreateDirectory(dir);
    }

    public int Uploads => _uploads;
    public int BlockReads => _blockReads;
    public int Deletes => _deletes;
    public TimeSpan ReadDelay { get; set; }
    public IEnumerable<string> ObjectFiles => Directory.EnumerateFiles(_dir, "*.bin");

    public Func<string, Task>? BeforeUpload { get; set; }

    public async Task<string> UploadAsync(string name, ICipherSource source, IProgress<long>? progress, CancellationToken ct)
    {
        if (BeforeUpload is not null) await BeforeUpload(name);
        var file = $"{Guid.NewGuid():N}.bin";
        var tmp = Path.Combine(_dir, file + ".part");
        var buf = new byte[BlockCrypto.CipherBlockSize];
        await using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write))
        {
            long done = 0;
            for (long i = 0; i < source.BlockCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                int n = source.ReadBlock(i, buf);
                await fs.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                progress?.Report(done);
            }
        }
        File.Move(tmp, Path.Combine(_dir, file));
        Interlocked.Increment(ref _uploads);
        return "file:" + file;
    }

    public async Task<byte[]> ReadBlockAsync(string location, long blockIndex, CancellationToken ct)
    {
        Interlocked.Increment(ref _blockReads);
        if (ReadDelay > TimeSpan.Zero) await Task.Delay(ReadDelay, ct);
        var path = PathOf(location);
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        long off = blockIndex * BlockCrypto.CipherBlockSize;
        if (off >= fs.Length) throw new IOException($"block {blockIndex} is outside of {location}");
        var buf = new byte[(int)Math.Min(BlockCrypto.CipherBlockSize, fs.Length - off)];
        fs.Position = off;
        await fs.ReadExactlyAsync(buf, ct);
        return buf;
    }

    public Task DeleteAsync(IReadOnlyCollection<string> locations, CancellationToken ct)
    {
        foreach (var loc in locations)
        {
            File.Delete(PathOf(loc));
            Interlocked.Increment(ref _deletes);
        }
        return Task.CompletedTask;
    }

    public Task<string?> GetManifestAsync(CancellationToken ct)
    {
        var p = Path.Combine(_dir, "manifest.json");
        return Task.FromResult(File.Exists(p) ? File.ReadAllText(p) : null);
    }

    public Task SetManifestAsync(string manifestJson, CancellationToken ct)
    {
        var p = Path.Combine(_dir, "manifest.json");
        File.WriteAllText(p + ".tmp", manifestJson);
        File.Move(p + ".tmp", p, overwrite: true);
        return Task.CompletedTask;
    }

    private string PathOf(string location)
    {
        if (!location.StartsWith("file:")) throw new ArgumentException("not a local location: " + location);
        var name = location[5..];
        if (name.Contains('/') || name.Contains('\\') || name.Contains("..")) throw new ArgumentException("bad location");
        return Path.Combine(_dir, name);
    }
}
