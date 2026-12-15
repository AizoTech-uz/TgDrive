using System.Collections.Concurrent;
using System.IO.Compression;
using System.Security.Cryptography;
using TgDrive.Core.Crypto;
using TgDrive.Core.Meta;
using TgDrive.Core.Storage;

namespace TgDrive.Core.Engine;

public sealed record DriveStatus(long Files, long Dirs, long Bytes, int PendingFiles, long PendingBytes,
    long CacheBytes, int Uploading, string? LastError, DateTime? LastBackupUtc);

public sealed class DriveEngine : IAsyncDisposable
{
    private const int KindData = 0;

    private readonly DriveOptions _o;
    private readonly MetaDb _db;
    private readonly IObjectStore _store;
    private readonly byte[] _master;
    private readonly BlockCache _cache;
    private readonly string _stagingDir;

    private readonly Dictionary<long, FileState> _files = new();
    private readonly object _filesLock = new();
    private readonly ConcurrentDictionary<long, ExtentMap> _extentMaps = new();
    private readonly ConcurrentDictionary<long, ObjectRow> _objects = new();
    private readonly ConcurrentDictionary<long, byte[]> _objectKeys = new();
    private readonly ConcurrentDictionary<(long, long), Lazy<Task<byte[]>>> _inflight = new();
    private readonly ConcurrentDictionary<long, long> _readEnd = new();
    private readonly HashSet<long> _activeObjects = new();
    private readonly SemaphoreSlim _roundLock = new(1, 1);
    private readonly SemaphoreSlim _wake = new(0, int.MaxValue);
    private readonly SemaphoreSlim _readAheadSlots;
    private readonly CancellationTokenSource _stop = new();

    private Manifest _manifest;
    private Task? _loop;
    private long _lastWriteTicks;
    private long _commits;
    private long _backedUpGen = -1, _seenGen = -1, _genChangedTicks;
    private int _uploading;
    private volatile string? _lastError;

    private sealed class FileState(long id)
    {
        public readonly long Id = id;
        public readonly object Lock = new();
        public FileStream? Staging;
        public long Size, MTime;
        public int Writers;
        public bool Modified;
        public bool Detached;
        public long LastChangeTicks;
        public CancellationTokenSource? Upload;
        public int Failures;
        public long RetryAfterTicks;
    }

    private sealed record ExtentMap(long[] Starts, ExtentRow[] Extents);

    private sealed record Candidate(long Id, long Size, long Version, CancellationTokenSource Cts);

    private DriveEngine(DriveOptions o, MetaDb db, IObjectStore store, byte[] masterKey, Manifest manifest)
    {
        _o = o;
        _db = db;
        _store = store;
        _master = masterKey;
        _manifest = manifest;
        _stagingDir = Path.Combine(o.DataDir, "staging");
        Directory.CreateDirectory(_stagingDir);
        _cache = new BlockCache(Path.Combine(o.DataDir, "cache"), o.DiskCacheBytes, o.MemoryCacheBlocks);
        _readAheadSlots = new SemaphoreSlim(Math.Max(1, o.ReadAheadBlocks), Math.Max(1, o.ReadAheadBlocks));
    }

    public static async Task<Manifest> InitializeAsync(IObjectStore store, byte[] masterKey, string passphrase, CancellationToken ct = default)
    {
        if (Manifest.Parse(await store.GetManifestAsync(ct)) is not null)
            throw new InvalidOperationException("this storage already contains a drive");
        var m = new Manifest { Key = KeyVault.Wrap(masterKey, passphrase), KeyCheck = Manifest.ComputeKeyCheck(masterKey) };
        await store.SetManifestAsync(m.ToJson(), ct);
        return m;
    }

    public static async Task<DriveEngine> OpenAsync(DriveOptions o, IObjectStore store, byte[] masterKey, CancellationToken ct = default)
    {
        Directory.CreateDirectory(o.DataDir);
        var manifest = Manifest.Parse(await store.GetManifestAsync(ct))
                       ?? throw new InvalidOperationException("the storage has no drive manifest (run setup first)");
        if (manifest.KeyCheck != Manifest.ComputeKeyCheck(masterKey))
            throw new CryptographicException("the key does not belong to this drive");

        var dbPath = Path.Combine(o.DataDir, "meta.db");
        bool restored = false;
        if (!File.Exists(dbPath) && manifest.Backups.Count > 0)
        {
            await RestoreDbAsync(store, masterKey, manifest.Backups[0], dbPath, ct);
            restored = true;
        }
        var db = new MetaDb(dbPath);
        var driveId = db.GetValue("drive_id");
        if (driveId is null) db.SetValue("drive_id", manifest.DriveId);
        else if (driveId != manifest.DriveId)
        {
            db.Dispose();
            throw new InvalidOperationException("the local database belongs to a different drive: " + dbPath);
        }
        if (restored)
        {
            int n = db.RevertAllDirty();
            o.Log?.Invoke($"metadata restored from backup ({manifest.Backups[0].TimeUtc}); {n} unsent file(s) reverted");
        }
        var e = new DriveEngine(o, db, store, masterKey, manifest);
        e.Recover();
        e._backedUpGen = -1;
        if (o.BackgroundWork) e._loop = Task.Run(e.LoopAsync);
        return e;
    }

    private void Recover()
    {
        var keep = new HashSet<long>();
        foreach (var (id, _, _) in _db.DirtyNodes())
        {
            var path = StagingPath(id);
            if (!File.Exists(path))
            {
                _db.RevertDirty(id);
                Log($"node {id}: staging file missing, reverted to the last uploaded content");
                continue;
            }
            var node = _db.Get(id)!;
            var fs = new FileState(id) { Staging = OpenStaging(path, FileMode.Open), MTime = node.MTime };
            fs.Size = fs.Staging.Length;
            if (fs.Size != node.Size) _db.UpdateFile(id, fs.Size, node.MTime, NodeState.Dirty, bumpVersion: true);
            _files[id] = fs;
            keep.Add(id);
        }
        foreach (var f in Directory.EnumerateFiles(_stagingDir))
        {
            if (long.TryParse(Path.GetFileNameWithoutExtension(f), out var id) && keep.Contains(id)) continue;
            TryDelete(f);
        }
        if (keep.Count > 0) Log($"{keep.Count} file(s) still waiting for upload");
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel();
        if (_loop is not null)
        {
            try { await _loop; } catch (OperationCanceledException) { }
        }
        await _roundLock.WaitAsync();
        lock (_filesLock)
        {
            foreach (var fs in _files.Values)
                lock (fs.Lock) { fs.Staging?.Dispose(); fs.Staging = null; fs.Detached = true; }
            _files.Clear();
        }
        _db.Dispose();
    }

    public MetaDb Db => _db;
    public Manifest Manifest => _manifest;

    public NodeRow? Resolve(string path) => Overlay(_db.Resolve(path));

    public NodeRow? Get(long id) => Overlay(_db.Get(id));

    public NodeRow? Lookup(long parent, string name) => Overlay(_db.Lookup(parent, name));

    public List<NodeRow> List(long dirId, string? afterKey = null, int limit = int.MaxValue) =>
        _db.Children(dirId, afterKey, limit).Select(n => Overlay(n)!).ToList();

    public NodeRow Create(long parent, string name, bool isDir, uint attrs) => _db.Create(parent, name, isDir, attrs);

    public void SetInfo(long id, uint? attrs, long? ctime, long? mtime, long? atime)
    {
        _db.SetInfo(id, attrs, ctime, mtime, atime);
        if (mtime is null) return;
        var fs = Acquire(id, create: false);
        if (fs is null) return;
        try { if (fs.Staging is not null) fs.MTime = mtime.Value; }
        finally { Release(fs); }
    }

    public void Delete(long id)
    {
        var node = _db.Get(id) ?? throw new FsException(FsError.NotFound);
        if (node.IsDir && _db.HasChildren(id)) throw new FsException(FsError.NotEmpty);
        _db.Delete(id);
        ForgetContent(id);
        _wake.Release();
    }

    public void Move(long id, long newParent, string newName, bool replace)
    {
        var replaced = _db.Move(id, newParent, newName, replace);
        if (replaced is long r) ForgetContent(r);
        _wake.Release();
    }

    private void ForgetContent(long id)
    {
        var fs = Acquire(id, create: false);
        if (fs is not null)
        {
            try
            {
                fs.Upload?.Cancel();
                DropStaging(fs);
                fs.Writers = 0;
            }
            finally { Release(fs); }
        }
        _extentMaps.TryRemove(id, out _);
        _readEnd.TryRemove(id, out _);
    }

    public void OpenWrite(long id)
    {
        var fs = Acquire(id, create: true)!;
        try { fs.Writers++; }
        finally { Release(fs); }
    }

    public void CloseWrite(long id)
    {
        var fs = Acquire(id, create: false);
        if (fs is null) return;
        try
        {
            if (fs.Writers > 0) fs.Writers--;
            if (fs.Modified) Persist(fs);
        }
        finally { Release(fs); }
        _wake.Release();
    }

    public void Flush(long id)
    {
        var fs = Acquire(id, create: false);
        if (fs is null) return;
        try
        {
            if (fs.Modified) Persist(fs);
            fs.Staging?.Flush(flushToDisk: true);
        }
        finally { Release(fs); }
    }

    public int Read(long id, long offset, Span<byte> dest)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var fs = Acquire(id, create: false);
        if (fs is not null)
        {
            try
            {
                if (fs.Staging is not null) return ReadStaging(fs, offset, dest);
            }
            finally { Release(fs); }
        }
        var node = _db.Get(id) ?? throw new FsException(FsError.NotFound);
        if (node.IsDir) throw new FsException(FsError.IsADirectory);
        return ReadExtents(id, node.Size, offset, dest, allowReadAhead: true);
    }

    public void Write(long id, long offset, ReadOnlySpan<byte> data)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var fs = Acquire(id, create: true)!;
        try
        {
            EnsureStaging(fs, keepUpTo: long.MaxValue);
            RandomAccess.Write(fs.Staging!.SafeFileHandle, data, offset);
            fs.Size = Math.Max(fs.Size, offset + data.Length);
            fs.MTime = MetaDb.Now();
            MarkModified(fs);
        }
        finally { Release(fs); }
    }

    public void SetSize(long id, long size)
    {
        if (size < 0) throw new ArgumentOutOfRangeException(nameof(size));
        var fs = Acquire(id, create: true)!;
        try
        {
            if (fs.Staging is null)
            {
                var node = _db.Get(id) ?? throw new FsException(FsError.NotFound);
                if (node.IsDir) throw new FsException(FsError.IsADirectory);
                if (node.Size == size) return;
            }
            EnsureStaging(fs, keepUpTo: size);
            fs.Staging!.SetLength(size);
            fs.Size = size;
            fs.MTime = MetaDb.Now();
            MarkModified(fs);
        }
        finally { Release(fs); }
    }

    private int ReadStaging(FileState fs, long offset, Span<byte> dest)
    {
        if (offset >= fs.Size) return 0;
        int want = (int)Math.Min(dest.Length, fs.Size - offset);
        int done = 0;
        while (done < want)
        {
            int n = RandomAccess.Read(fs.Staging!.SafeFileHandle, dest[done..want], offset + done);
            if (n <= 0) { dest[done..want].Clear(); done = want; break; }
            done += n;
        }
        return done;
    }

    private void MarkModified(FileState fs)
    {
        fs.Modified = true;
        fs.LastChangeTicks = Environment.TickCount64;
        _lastWriteTicks = fs.LastChangeTicks;
        fs.Upload?.Cancel();
    }

    private void Persist(FileState fs)
    {
        fs.Modified = false;
        _db.UpdateFile(fs.Id, fs.Size, fs.MTime, NodeState.Dirty, bumpVersion: true);
        fs.LastChangeTicks = Environment.TickCount64;
    }

    private void EnsureStaging(FileState fs, long keepUpTo)
    {
        if (fs.Staging is not null) return;
        var node = _db.Get(fs.Id) ?? throw new FsException(FsError.NotFound);
        if (node.IsDir) throw new FsException(FsError.IsADirectory);
        var path = StagingPath(fs.Id);
        var st = OpenStaging(path, FileMode.Create);
        long keep = Math.Min(node.Size, keepUpTo);
        try
        {
            var buf = new byte[BlockCrypto.PlainBlockSize];
            for (long pos = 0; pos < keep;)
            {
                int n = ReadExtents(fs.Id, node.Size, pos, buf.AsSpan(0, (int)Math.Min(buf.Length, keep - pos)), allowReadAhead: false);
                if (n <= 0) throw new IOException("unexpected end of remote content");
                RandomAccess.Write(st.SafeFileHandle, buf.AsSpan(0, n), pos);
                pos += n;
            }
            st.SetLength(keep);
        }
        catch
        {
            st.Dispose();
            TryDelete(path);
            throw;
        }
        fs.Staging = st;
        fs.Size = keep;
        fs.MTime = node.MTime;
        _db.UpdateFile(fs.Id, keep, node.MTime, NodeState.Dirty, bumpVersion: true);
    }

    private void DropStaging(FileState fs)
    {
        if (fs.Staging is null) return;
        fs.Staging.Dispose();
        fs.Staging = null;
        fs.Modified = false;
        TryDelete(StagingPath(fs.Id));
    }

    private string StagingPath(long id) => Path.Combine(_stagingDir, id + ".dat");

    private static FileStream OpenStaging(string path, FileMode mode) =>
        new(path, mode, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess);

    private NodeRow? Overlay(NodeRow? n)
    {
        if (n is null || n.IsDir) return n;
        FileState? fs;
        lock (_filesLock) _files.TryGetValue(n.Id, out fs);
        if (fs is null) return n;
        lock (fs.Lock)
        {
            if (fs.Detached || fs.Staging is null) return n;
            return n with { Size = fs.Size, MTime = fs.MTime };
        }
    }

    private FileState? Acquire(long id, bool create)
    {
        while (true)
        {
            FileState? fs;
            lock (_filesLock)
            {
                if (!_files.TryGetValue(id, out fs) && create)
                {
                    fs = new FileState(id);
                    _files[id] = fs;
                }
            }
            if (fs is null) return null;
            Monitor.Enter(fs.Lock);
            if (!fs.Detached) return fs;
            Monitor.Exit(fs.Lock);
        }
    }

    private void Release(FileState fs)
    {
        if (fs.Staging is null && fs.Writers == 0 && fs.Upload is null && !fs.Modified)
        {
            fs.Detached = true;
            lock (_filesLock)
                if (_files.TryGetValue(fs.Id, out var cur) && ReferenceEquals(cur, fs)) _files.Remove(fs.Id);
        }
        Monitor.Exit(fs.Lock);
    }

    private int ReadExtents(long id, long size, long offset, Span<byte> dest, bool allowReadAhead)
    {
        if (offset >= size) return 0;
        int want = (int)Math.Min(dest.Length, size - offset);
        var map = _extentMaps.GetOrAdd(id, BuildExtentMap);
        int i = Array.BinarySearch(map.Starts, offset);
        if (i < 0) i = ~i - 1;
        int done = 0;
        long pos = offset;
        ObjectRow? lastObj = null;
        long lastBlock = -1;
        while (done < want)
        {
            if (i < 0 || i >= map.Extents.Length)
                throw new IOException($"file {id}: no stored data at offset {pos}");
            var e = map.Extents[i];
            long inExt = pos - map.Starts[i];
            long take = Math.Min(e.Length - inExt, want - done);
            var obj = GetObjectRow(e.Object);
            long objPos = e.ObjOffset + inExt;
            while (take > 0)
            {
                long blk = objPos / BlockCrypto.PlainBlockSize;
                int inner = (int)(objPos % BlockCrypto.PlainBlockSize);
                var plain = GetPlainBlockAsync(obj, blk).GetAwaiter().GetResult();
                int n = (int)Math.Min(take, plain.Length - inner);
                if (n <= 0) throw new IOException($"object {obj.Id}: block {blk} is shorter than expected");
                plain.AsSpan(inner, n).CopyTo(dest[done..]);
                done += n; pos += n; objPos += n; take -= n;
                lastObj = obj; lastBlock = blk;
            }
            i++;
        }
        if (allowReadAhead && _o.ReadAheadBlocks > 0 && lastObj is not null)
        {
            const long near = 4L * BlockCrypto.PlainBlockSize;
            bool sequential = offset == 0 ||
                              (_readEnd.TryGetValue(id, out var prevEnd) && offset >= prevEnd - near && offset <= prevEnd + near);
            _readEnd[id] = offset + done;
            if (sequential) ScheduleReadAhead(lastObj, lastBlock);
        }
        return done;
    }

    private ExtentMap BuildExtentMap(long id)
    {
        var ext = _db.Extents(id).ToArray();
        var starts = new long[ext.Length];
        long s = 0;
        for (int k = 0; k < ext.Length; k++) { starts[k] = s; s += ext[k].Length; }
        return new ExtentMap(starts, ext);
    }

    private ObjectRow GetObjectRow(long id) =>
        _objects.GetOrAdd(id, i => _db.GetObject(i) is { Location: not null } o
            ? o : throw new IOException($"object {i} is missing or was never uploaded"));

    private byte[] ObjectKey(ObjectRow o) => _objectKeys.GetOrAdd(o.Id, _ => BlockCrypto.DeriveObjectKey(_master, o.Salt));

    private async Task<byte[]> GetPlainBlockAsync(ObjectRow obj, long blk)
    {
        var hit = _cache.GetPlain(obj.Id, blk);
        if (hit is not null) return hit;
        var key = (obj.Id, blk);
        var lazy = _inflight.GetOrAdd(key, _ => new Lazy<Task<byte[]>>(() => FetchPlainAsync(obj, blk)));
        try { return await lazy.Value; }
        finally { _inflight.TryRemove(new KeyValuePair<(long, long), Lazy<Task<byte[]>>>(key, lazy)); }
    }

    private async Task<byte[]> FetchPlainAsync(ObjectRow obj, long blk)
    {
        int plainLen = BlockCrypto.PlainBlockLength(obj.PlainSize, blk);
        if (plainLen <= 0) throw new IOException($"object {obj.Id}: block {blk} out of range");
        var key = ObjectKey(obj);
        for (int attempt = 0; ; attempt++)
        {
            var cipher = attempt == 0 ? _cache.GetCipher(obj.Id, blk) : null;
            bool fromCache = cipher is not null;
            cipher ??= await _store.ReadBlockAsync(obj.Location!, blk, _stop.Token);
            var plain = new byte[plainLen];
            try
            {
                if (cipher.Length != plainLen + BlockCrypto.TagSize) throw new CryptographicException("wrong block length");
                BlockCrypto.DecryptBlock(key, obj.Salt, blk, cipher, plain);
            }
            catch (CryptographicException ex)
            {
                if (fromCache) { _cache.Remove(obj.Id, blk); continue; }
                throw new IOException($"object {obj.Id} block {blk}: integrity check failed ({ex.Message})", ex);
            }
            if (!fromCache) _cache.PutCipher(obj.Id, blk, cipher);
            _cache.PutPlain(obj.Id, blk, plain);
            return plain;
        }
    }

    private void ScheduleReadAhead(ObjectRow obj, long lastBlock)
    {
        long count = BlockCrypto.BlockCount(obj.PlainSize);
        for (long b = lastBlock + 1; b <= lastBlock + _o.ReadAheadBlocks && b < count; b++)
        {
            if (_cache.GetPlain(obj.Id, b) is not null || _cache.HasCipher(obj.Id, b) || _inflight.ContainsKey((obj.Id, b))) continue;
            if (!_readAheadSlots.Wait(0)) return;
            long blk = b;
            _ = Task.Run(async () =>
            {
                try { await GetPlainBlockAsync(obj, blk); }
                catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
                catch (Exception ex) { Log("read-ahead: " + ex.Message); }
                finally { _readAheadSlots.Release(); }
            });
        }
    }

    private async Task LoopAsync()
    {
        var ct = _stop.Token;
        long nextGc = 0;
        while (!ct.IsCancellationRequested)
        {
            try { await _wake.WaitAsync(TimeSpan.FromSeconds(1), ct); }
            catch (OperationCanceledException) { break; }
            try { await _roundLock.WaitAsync(ct); }
            catch (OperationCanceledException) { break; }
            try
            {
                await UploadRoundAsync(force: false, ct);
                long now = Environment.TickCount64;
                if (now >= nextGc)
                {
                    await GcAsync(ct);
                    nextGc = now + (long)_o.GcInterval.TotalMilliseconds;
                }
                await BackupIfNeededAsync(force: false, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                Log("background: " + ex);
            }
            finally { _roundLock.Release(); }
        }
    }

    public async Task SyncAsync(CancellationToken ct = default)
    {
        await _roundLock.WaitAsync(ct);
        try
        {
            int idle = 0;
            for (int round = 0; round < 100 && idle < 2 && _db.DirtyNodes().Count > 0; round++)
            {
                long before = Interlocked.Read(ref _commits);
                await UploadRoundAsync(force: true, ct);
                idle = Interlocked.Read(ref _commits) == before ? idle + 1 : 0;
            }
            await GcAsync(ct);
            await BackupIfNeededAsync(force: true, ct);
            await GcAsync(ct);
        }
        finally { _roundLock.Release(); }
    }

    private async Task UploadRoundAsync(bool force, CancellationToken ct)
    {
        long now = Environment.TickCount64;
        long debounce = (long)_o.UploadDebounce.TotalMilliseconds;
        var big = new List<Candidate>();
        var small = new List<Candidate>();
        long oldestSmall = long.MaxValue;
        foreach (var (id, _, dbVersion) in _db.DirtyNodes())
        {
            var fs = Acquire(id, create: false);
            if (fs is null)
            {
                _db.RevertDirty(id);
                Log($"node {id}: dirty without local data, reverted");
                continue;
            }
            try
            {
                if (fs.Staging is null) { _db.RevertDirty(id); continue; }
                if (fs.Upload is not null) continue;
                long quiet = now - fs.LastChangeTicks;
                if (!force)
                {
                    if (now < fs.RetryAfterTicks) continue;
                    long wait = fs.Writers > 0 ? (long)_o.OpenFileQuiet.TotalMilliseconds : debounce;
                    if (quiet < wait) continue;
                }
                if (fs.Modified) Persist(fs);
                long version = _db.Get(id)?.Version ?? dbVersion;
                if (fs.Size == 0)
                {
                    if (_db.CommitFile(id, version, []))
                    {
                        DropStaging(fs);
                        _extentMaps.TryRemove(id, out _);
                        Interlocked.Increment(ref _commits);
                    }
                    continue;
                }
                var c = new Candidate(id, fs.Size, version, CancellationTokenSource.CreateLinkedTokenSource(ct));
                fs.Upload = c.Cts;
                if (fs.Size > _o.SmallFileThreshold) big.Add(c);
                else
                {
                    small.Add(c);
                    oldestSmall = Math.Min(oldestSmall, fs.LastChangeTicks);
                }
            }
            finally { Release(fs); }
        }

        foreach (var c in big) await UploadBigAsync(c);

        if (small.Count > 0)
        {
            long total = small.Sum(c => c.Size);
            bool flush = force || total >= _o.PackTargetBytes ||
                         now - Interlocked.Read(ref _lastWriteTicks) >= debounce ||
                         now - oldestSmall >= (long)_o.PackMaxWait.TotalMilliseconds;
            if (!flush)
            {
                foreach (var c in small) EndUpload(c);
                return;
            }
            var pack = new List<Candidate>();
            long packBytes = 0;
            foreach (var c in small)
            {
                if (pack.Count > 0 && packBytes + c.Size > _o.PackTargetBytes)
                {
                    await UploadPackAsync(pack);
                    pack = [];
                    packBytes = 0;
                }
                pack.Add(c);
                packBytes += c.Size;
            }
            if (pack.Count > 0) await UploadPackAsync(pack);
        }
    }

    private async Task UploadBigAsync(Candidate c)
    {
        var objIds = new List<long>();
        Interlocked.Increment(ref _uploading);
        try
        {
            var extents = new List<ExtentRow>();
            await using (var reader = new FileStream(StagingPath(c.Id), FileMode.Open, FileAccess.Read,
                             FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.RandomAccess))
            {
                long per = (long)_o.MaxObjectBlocks * BlockCrypto.PlainBlockSize;
                for (long start = 0; start < c.Size; start += per)
                {
                    long len = Math.Min(per, c.Size - start);
                    var source = new FileRangeSource(reader.SafeFileHandle, start, len);
                    long objId = await UploadObjectAsync(source, $"f{c.Id}", objIds, c.Cts.Token);
                    extents.Add(new ExtentRow(objId, 0, len));
                }
            }
            if (TryCommit(c, extents)) Log($"uploaded file {c.Id} ({c.Size:N0} bytes, {extents.Count} object(s))");
        }
        catch (OperationCanceledException) when (!_stop.IsCancellationRequested)
        {
            Log($"file {c.Id} changed during upload, will retry");
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            UploadFailed(c, ex);
        }
        finally
        {
            Interlocked.Decrement(ref _uploading);
            EndUpload(c);
            lock (_activeObjects) _activeObjects.ExceptWith(objIds);
        }
    }

    private async Task UploadPackAsync(List<Candidate> items)
    {
        var objIds = new List<long>();
        Interlocked.Increment(ref _uploading);
        try
        {
            var buffer = new byte[items.Sum(c => c.Size)];
            var placed = new List<(Candidate C, long Offset)>();
            long off = 0;
            foreach (var c in items)
            {
                var fs = Acquire(c.Id, create: false);
                if (fs is null) continue;
                try
                {
                    if (fs.Staging is null || fs.Modified || c.Cts.IsCancellationRequested || fs.Size != c.Size) continue;
                    if (ReadStaging(fs, 0, buffer.AsSpan((int)off, (int)c.Size)) != c.Size) continue;
                }
                finally { Release(fs); }
                placed.Add((c, off));
                off += c.Size;
            }
            if (placed.Count == 0) return;
            long objId = await UploadObjectAsync(new MemorySource(buffer, 0, (int)off), "pack", objIds, _stop.Token);
            int ok = 0;
            foreach (var (c, o) in placed)
                if (TryCommit(c, [new ExtentRow(objId, o, c.Size)])) ok++;
            Log($"uploaded pack of {ok}/{placed.Count} small file(s), {off:N0} bytes");
        }
        catch (Exception ex) when (!_stop.IsCancellationRequested)
        {
            foreach (var c in items) UploadFailed(c, ex);
        }
        finally
        {
            Interlocked.Decrement(ref _uploading);
            foreach (var c in items) EndUpload(c);
            lock (_activeObjects) _activeObjects.ExceptWith(objIds);
        }
    }

    private async Task<long> UploadObjectAsync(IPlainSource source, string name, List<long> active, CancellationToken ct)
    {
        var salt = BlockCrypto.NewSalt();
        long objId = _db.InsertObject(KindData, salt, source.Length);
        active.Add(objId);
        lock (_activeObjects) _activeObjects.Add(objId);
        var key = BlockCrypto.DeriveObjectKey(_master, salt);
        var loc = await _store.UploadAsync($"{name}-{objId}.bin", new EncryptedSource(key, salt, source), null, ct);
        _db.SetObjectLocation(objId, loc);
        return objId;
    }

    private bool TryCommit(Candidate c, List<ExtentRow> extents)
    {
        var fs = Acquire(c.Id, create: false);
        if (fs is null) return false;
        try
        {
            if (fs.Modified || c.Cts.IsCancellationRequested) return false;
            if (!_db.CommitFile(c.Id, c.Version, extents)) return false;
            DropStaging(fs);
            fs.Failures = 0;
            Interlocked.Increment(ref _commits);
            _extentMaps.TryRemove(c.Id, out _);
            return true;
        }
        finally { Release(fs); }
    }

    private void UploadFailed(Candidate c, Exception ex)
    {
        _lastError = ex.Message;
        var fs = Acquire(c.Id, create: false);
        if (fs is null) return;
        try
        {
            fs.Failures++;
            long delay = Math.Min(300_000, 2_000L << Math.Min(fs.Failures, 8));
            fs.RetryAfterTicks = Environment.TickCount64 + delay;
            Log($"upload of file {c.Id} failed (attempt {fs.Failures}, retry in {delay / 1000}s): {ex.Message}");
        }
        finally { Release(fs); }
    }

    private void EndUpload(Candidate c)
    {
        var fs = Acquire(c.Id, create: false);
        if (fs is not null)
        {
            try { if (ReferenceEquals(fs.Upload, c.Cts)) fs.Upload = null; }
            finally { Release(fs); }
        }
        c.Cts.Dispose();
    }

    private async Task GcAsync(CancellationToken ct)
    {
        HashSet<long> active;
        lock (_activeObjects) active = [.. _activeObjects];
        _db.MarkDeadObjects(active);
        long deadBefore = _manifest.Backups.Count == 0 ? MetaDb.Now() + 1 : _manifest.Backups.Min(b => b.TimeUtc);
        var dead = _db.DeadObjects(deadBefore);
        if (dead.Count == 0) return;
        var locs = dead.Where(d => d.Location is not null).Select(d => d.Location!).ToList();
        if (locs.Count > 0) await _store.DeleteAsync(locs, ct);
        var ids = dead.Select(d => d.Id).ToList();
        _db.DeleteObjects(ids);
        foreach (var id in ids) { _objects.TryRemove(id, out _); _objectKeys.TryRemove(id, out _); }
        _cache.RemoveObjects(ids);
        Log($"deleted {ids.Count} unused object(s)");
    }

    private async Task BackupIfNeededAsync(bool force, CancellationToken ct)
    {
        if (_o.MetaBackupsKept <= 0) return;
        long gen = _db.ChangeGeneration;
        long now = Environment.TickCount64;
        if (gen != _seenGen) { _seenGen = gen; _genChangedTicks = now; }
        if (gen == _backedUpGen) return;
        if (!force && now - _genChangedTicks < (long)_o.MetaBackupDelay.TotalMilliseconds) return;
        await BackupNowAsync(ct);
    }

    private async Task BackupNowAsync(CancellationToken ct)
    {
        long gen = _db.ChangeGeneration;
        long snapTime = MetaDb.Now();
        var tmp = Path.Combine(_o.DataDir, "meta-backup.tmp");
        _db.BackupTo(tmp);
        byte[] packed;
        using (var ms = new MemoryStream())
        {
            await using (var z = new GZipStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            await using (var f = File.OpenRead(tmp))
                await f.CopyToAsync(z, ct);
            packed = ms.ToArray();
        }
        TryDelete(tmp);
        var salt = BlockCrypto.NewSalt();
        var key = BlockCrypto.DeriveObjectKey(_master, salt);
        var loc = await _store.UploadAsync($"meta-{snapTime}.bin", new EncryptedSource(key, salt, new MemorySource(packed)), null, ct);
        var m = _manifest.Clone();
        m.Backups.Insert(0, new MetaBackup { Location = loc, Salt = Convert.ToBase64String(salt), Size = packed.Length, TimeUtc = snapTime });
        var removed = m.Backups.Skip(_o.MetaBackupsKept).ToList();
        m.Backups = m.Backups.Take(_o.MetaBackupsKept).ToList();
        await _store.SetManifestAsync(m.ToJson(), ct);
        _manifest = m;
        _backedUpGen = gen;
        if (removed.Count > 0)
        {
            try { await _store.DeleteAsync(removed.Select(b => b.Location).ToList(), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { Log("old backup cleanup: " + ex.Message); }
        }
        Log($"metadata backup uploaded ({packed.Length:N0} bytes)");
    }

    private static async Task RestoreDbAsync(IObjectStore store, byte[] master, MetaBackup b, string dbPath, CancellationToken ct)
    {
        var salt = Convert.FromBase64String(b.Salt);
        var packed = await DownloadObjectAsync(store, b.Location, BlockCrypto.DeriveObjectKey(master, salt), salt, b.Size, ct);
        var tmp = dbPath + ".restore";
        await using (var z = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress))
        await using (var f = File.Create(tmp))
            await z.CopyToAsync(f, ct);
        File.Move(tmp, dbPath, overwrite: true);
    }

    private static async Task<byte[]> DownloadObjectAsync(IObjectStore store, string loc, byte[] key, byte[] salt, long size, CancellationToken ct)
    {
        var result = new byte[size];
        for (long blk = 0; blk < BlockCrypto.BlockCount(size); blk++)
        {
            var cipher = await store.ReadBlockAsync(loc, blk, ct);
            int len = BlockCrypto.PlainBlockLength(size, blk);
            if (cipher.Length != len + BlockCrypto.TagSize) throw new IOException("backup block has a wrong length");
            BlockCrypto.DecryptBlock(key, salt, blk, cipher, result.AsSpan((int)(blk * BlockCrypto.PlainBlockSize), len));
        }
        return result;
    }

    public DriveStatus GetStatus()
    {
        var (files, dirs, bytes) = _db.Totals();
        var dirty = _db.DirtyNodes();
        var last = _manifest.Backups.FirstOrDefault();
        return new DriveStatus(files, dirs, bytes, dirty.Count, dirty.Sum(d => d.Size), _cache.DiskBytes,
            Volatile.Read(ref _uploading), _lastError,
            last is null ? null : DateTime.FromFileTimeUtc(last.TimeUtc));
    }

    public void ClearCache(bool disk)
    {
        if (disk) _cache.ClearAll(); else _cache.ClearMemory();
    }

    private void Log(string msg) => _o.Log?.Invoke(msg);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
