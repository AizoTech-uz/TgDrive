namespace TgDrive.Core.Engine;

public sealed class BlockCache
{
    private readonly string _dir;
    private readonly long _maxDiskBytes;
    private readonly int _memBlocks;
    private readonly object _lock = new();
    private readonly Dictionary<(long, long), (long Size, long Stamp)> _disk = new();
    private readonly Dictionary<(long, long), LinkedListNode<((long, long) Key, byte[] Data)>> _mem = new();
    private readonly LinkedList<((long, long) Key, byte[] Data)> _memOrder = new();
    private long _diskBytes, _stamp;

    public BlockCache(string dir, long maxDiskBytes, int memBlocks)
    {
        _dir = dir;
        _maxDiskBytes = maxDiskBytes;
        _memBlocks = memBlocks;
        Directory.CreateDirectory(dir);
        foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*.blk"))
        {
            if (TryParse(f.Name, out var key))
            {
                _disk[key] = (f.Length, f.LastWriteTimeUtc.Ticks);
                _diskBytes += f.Length;
            }
            else f.Delete();
        }
        _stamp = DateTime.UtcNow.Ticks;
    }

    public long DiskBytes { get { lock (_lock) return _diskBytes; } }

    public byte[]? GetPlain(long obj, long block)
    {
        lock (_lock)
        {
            if (!_mem.TryGetValue((obj, block), out var node)) return null;
            _memOrder.Remove(node);
            _memOrder.AddFirst(node);
            return node.Value.Data;
        }
    }

    public void PutPlain(long obj, long block, byte[] data)
    {
        if (_memBlocks <= 0) return;
        lock (_lock)
        {
            if (_mem.TryGetValue((obj, block), out var old)) { _memOrder.Remove(old); _mem.Remove((obj, block)); }
            _mem[(obj, block)] = _memOrder.AddFirst(((obj, block), data));
            while (_mem.Count > _memBlocks)
            {
                var last = _memOrder.Last!;
                _memOrder.RemoveLast();
                _mem.Remove(last.Value.Key);
            }
        }
    }

    public bool HasCipher(long obj, long block)
    {
        lock (_lock) return _disk.ContainsKey((obj, block));
    }

    public byte[]? GetCipher(long obj, long block)
    {
        string path;
        lock (_lock)
        {
            if (!_disk.TryGetValue((obj, block), out var e)) return null;
            _disk[(obj, block)] = (e.Size, ++_stamp);
            path = PathOf(obj, block);
        }
        try { return File.ReadAllBytes(path); }
        catch (IOException) { Remove(obj, block); return null; }
    }

    public void PutCipher(long obj, long block, byte[] data)
    {
        if (_maxDiskBytes <= 0) return;
        var path = PathOf(obj, block);
        var tmp = path + "." + Environment.CurrentManagedThreadId + ".tmp";
        File.WriteAllBytes(tmp, data);
        File.Move(tmp, path, overwrite: true);
        List<string> evict = [];
        lock (_lock)
        {
            if (_disk.TryGetValue((obj, block), out var old)) _diskBytes -= old.Size;
            _disk[(obj, block)] = (data.Length, ++_stamp);
            _diskBytes += data.Length;
            if (_diskBytes > _maxDiskBytes)
            {
                long target = _maxDiskBytes * 9 / 10;
                foreach (var (key, e) in _disk.OrderBy(kv => kv.Value.Stamp).ToList())
                {
                    if (_diskBytes <= target) break;
                    if (key == (obj, block)) continue;
                    _disk.Remove(key);
                    _diskBytes -= e.Size;
                    evict.Add(PathOf(key.Item1, key.Item2));
                }
            }
        }
        foreach (var p in evict) TryDelete(p);
    }

    public void Remove(long obj, long block)
    {
        lock (_lock)
        {
            if (_disk.Remove((obj, block), out var e)) _diskBytes -= e.Size;
            if (_mem.Remove((obj, block), out var node)) _memOrder.Remove(node);
        }
        TryDelete(PathOf(obj, block));
    }

    public void RemoveObjects(IReadOnlyCollection<long> objects)
    {
        if (objects.Count == 0) return;
        var set = objects.ToHashSet();
        List<(long, long)> keys;
        lock (_lock) keys = _disk.Keys.Where(k => set.Contains(k.Item1)).Concat(_mem.Keys.Where(k => set.Contains(k.Item1))).Distinct().ToList();
        foreach (var (o, b) in keys) Remove(o, b);
    }

    public void ClearMemory()
    {
        lock (_lock) { _mem.Clear(); _memOrder.Clear(); }
    }

    public void ClearAll()
    {
        List<(long, long)> keys;
        lock (_lock) keys = _disk.Keys.ToList();
        foreach (var (o, b) in keys) Remove(o, b);
        ClearMemory();
    }

    private string PathOf(long obj, long block) => Path.Combine(_dir, $"{obj}_{block}.blk");

    private static bool TryParse(string name, out (long, long) key)
    {
        key = default;
        var parts = Path.GetFileNameWithoutExtension(name).Split('_');
        if (parts.Length == 2 && long.TryParse(parts[0], out var o) && long.TryParse(parts[1], out var b)) { key = (o, b); return true; }
        return false;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
