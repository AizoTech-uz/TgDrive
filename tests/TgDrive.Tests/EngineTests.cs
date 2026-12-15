using System.Security.Cryptography;
using TgDrive.Core.Crypto;
using TgDrive.Core.Engine;
using TgDrive.Core.Meta;
using TgDrive.Core.Storage;

namespace TgDrive.Tests;

[TestClass]
public sealed class EngineTests
{
    private const uint FileAttrs = 0x80;
    private string _root = "";
    private LocalObjectStore _store = null!;
    private byte[] _master = null!;
    private readonly List<string> _log = [];

    [TestInitialize]
    public async Task Init()
    {
        _root = Path.Combine(Path.GetTempPath(), "tgdrive-tests", Guid.NewGuid().ToString("N"));
        _store = new LocalObjectStore(Path.Combine(_root, "remote"));
        _master = KeyVault.NewMasterKey();
        await DriveEngine.InitializeAsync(_store, _master, "password");
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private DriveOptions Options(string data = "pc1", int maxObjectBlocks = 512, int backupsKept = 0) => new()
    {
        DataDir = Path.Combine(_root, data),
        MaxObjectBlocks = maxObjectBlocks,
        MetaBackupsKept = backupsKept,
        BackgroundWork = false,
        UploadDebounce = TimeSpan.Zero,
        Log = m => { lock (_log) _log.Add(m); },
    };

    private Task<DriveEngine> Open(DriveOptions? o = null) => DriveEngine.OpenAsync(o ?? Options(), _store, _master);

    private static long WriteFile(DriveEngine e, long parent, string name, byte[] data)
    {
        var n = e.Lookup(parent, name) ?? e.Create(parent, name, isDir: false, FileAttrs);
        e.OpenWrite(n.Id);
        e.SetSize(n.Id, 0);
        for (int off = 0; off < data.Length; off += 65536)
            e.Write(n.Id, off, data.AsSpan(off, Math.Min(65536, data.Length - off)));
        e.CloseWrite(n.Id);
        return n.Id;
    }

    private static byte[] ReadAll(DriveEngine e, long id, int chunk = 65536)
    {
        var size = e.Get(id)!.Size;
        var result = new byte[size];
        for (long off = 0; off < size;)
        {
            int n = e.Read(id, off, result.AsSpan((int)off, (int)Math.Min(chunk, size - off)));
            Assert.IsTrue(n > 0);
            off += n;
        }
        return result;
    }

    [TestMethod]
    public async Task WriteSyncReadBackFromRemote()
    {
        await using var e = await Open();
        var dir = e.Create(MetaDb.RootId, "Hujjatlar", isDir: true, 0x10);
        var data = RandomNumberGenerator.GetBytes(3 * 1024 * 1024 + 77);
        long id = WriteFile(e, dir.Id, "katta.bin", data);

        CollectionAssert.AreEqual(data, ReadAll(e, id), "readable from staging before upload");
        Assert.AreEqual(1, e.GetStatus().PendingFiles);

        await e.SyncAsync();
        Assert.AreEqual(0, e.GetStatus().PendingFiles);
        Assert.AreEqual(1, _store.Uploads);
        Assert.IsFalse(Directory.EnumerateFiles(Path.Combine(_root, "pc1", "staging")).Any(), "staging cleaned");

        e.ClearCache(disk: true);
        int readsBefore = _store.BlockReads;
        CollectionAssert.AreEqual(data, ReadAll(e, id), "readable from remote");
        Assert.IsTrue(_store.BlockReads > readsBefore);

        Assert.AreEqual(id, e.Resolve(@"\Hujjatlar\KATTA.BIN")?.Id, "case-insensitive path lookup");
    }

    [TestMethod]
    public async Task RemoteDataIsEncrypted()
    {
        await using var e = await Open();
        var marker = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("MAXFIY-MATN-", 5000)));
        WriteFile(e, MetaDb.RootId, "secret.txt", marker);
        await e.SyncAsync();
        foreach (var f in _store.ObjectFiles)
            Assert.IsTrue(File.ReadAllBytes(f).AsSpan().IndexOf("MAXFIY-MATN"u8) < 0, "plaintext found in remote object");
    }

    [TestMethod]
    public async Task SmallFilesArePackedIntoOneObject()
    {
        await using var e = await Open();
        var files = new Dictionary<long, byte[]>();
        for (int i = 0; i < 60; i++)
        {
            var d = RandomNumberGenerator.GetBytes(Random.Shared.Next(0, 50_000));
            files[WriteFile(e, MetaDb.RootId, $"rasm{i:D3}.jpg", d)] = d;
        }
        await e.SyncAsync();
        Assert.AreEqual(1, _store.Uploads, "60 small files -> 1 pack");
        e.ClearCache(disk: true);
        foreach (var (id, d) in files) CollectionAssert.AreEqual(d, ReadAll(e, id));
        Assert.AreEqual(60, e.List(MetaDb.RootId).Count);
    }

    [TestMethod]
    public async Task LargeFileSpansSeveralObjectsAndRandomReadsWork()
    {
        await using var e = await Open(Options(maxObjectBlocks: 2));
        var data = RandomNumberGenerator.GetBytes(7 * 1024 * 1024 + 5);
        long id = WriteFile(e, MetaDb.RootId, "video.mp4", data);
        await e.SyncAsync();
        Assert.AreEqual(4, _store.Uploads);
        e.ClearCache(disk: true);

        var rnd = new Random(42);
        for (int k = 0; k < 200; k++)
        {
            long off = rnd.NextInt64(0, data.Length);
            int len = rnd.Next(1, 3_000_000);
            var buf = new byte[len];
            int n = e.Read(id, off, buf);
            Assert.AreEqual((int)Math.Min(len, data.Length - off), n);
            CollectionAssert.AreEqual(data.AsSpan((int)off, n).ToArray(), buf.AsSpan(0, n).ToArray(), $"range {off}+{len}");
        }
        Assert.AreEqual(0, e.Read(id, data.Length, new byte[10]), "read at EOF");
    }

    [TestMethod]
    public async Task SequentialReadDownloadsEachBlockOnce()
    {
        await using var e = await Open();
        var data = RandomNumberGenerator.GetBytes(10 * 1024 * 1024);
        long id = WriteFile(e, MetaDb.RootId, "film.mkv", data);
        await e.SyncAsync();
        e.ClearCache(disk: true);
        int before = _store.BlockReads;
        CollectionAssert.AreEqual(data, ReadAll(e, id, chunk: 4096 * 16));
        await Task.Delay(200);
        Assert.AreEqual((int)BlockCrypto.BlockCount(data.Length), _store.BlockReads - before);
    }

    [TestMethod]
    public async Task ModifyMiddleOfUploadedFile()
    {
        await using var e = await Open();
        var data = RandomNumberGenerator.GetBytes(2_500_000);
        long id = WriteFile(e, MetaDb.RootId, "doc.bin", data);
        await e.SyncAsync();
        e.ClearCache(disk: true);

        var patch = RandomNumberGenerator.GetBytes(10_000);
        e.OpenWrite(id);
        e.Write(id, 1_200_000, patch);
        e.CloseWrite(id);
        patch.CopyTo(data, 1_200_000);
        CollectionAssert.AreEqual(data, ReadAll(e, id), "before re-upload");

        await e.SyncAsync();
        e.ClearCache(disk: true);
        CollectionAssert.AreEqual(data, ReadAll(e, id), "after re-upload");
    }

    [TestMethod]
    public async Task TruncateAndExtend()
    {
        await using var e = await Open();
        var data = RandomNumberGenerator.GetBytes(3_000_000);
        long id = WriteFile(e, MetaDb.RootId, "t.bin", data);
        await e.SyncAsync();

        e.OpenWrite(id);
        e.SetSize(id, 1_000_000);
        e.CloseWrite(id);
        Assert.AreEqual(1_000_000, e.Get(id)!.Size);
        await e.SyncAsync();
        e.ClearCache(disk: true);
        CollectionAssert.AreEqual(data.AsSpan(0, 1_000_000).ToArray(), ReadAll(e, id));

        e.OpenWrite(id);
        e.SetSize(id, 1_500_000);
        e.CloseWrite(id);
        await e.SyncAsync();
        var back = ReadAll(e, id);
        Assert.AreEqual(1_500_000, back.Length);
        Assert.IsTrue(back.AsSpan(1_000_000).IndexOfAnyExcept((byte)0) < 0, "extension is zero-filled");
    }

    [TestMethod]
    public async Task OverwriteAndDeleteCollectGarbage()
    {
        await using var e = await Open();
        long id = WriteFile(e, MetaDb.RootId, "a.bin", RandomNumberGenerator.GetBytes(6_000_000));
        await e.SyncAsync();
        Assert.AreEqual(1, _store.ObjectFiles.Count());

        WriteFile(e, MetaDb.RootId, "a.bin", RandomNumberGenerator.GetBytes(5_000_000));
        await e.SyncAsync();
        Assert.AreEqual(1, _store.ObjectFiles.Count(), "old version deleted");

        e.Delete(id);
        await e.SyncAsync();
        Assert.AreEqual(0, _store.ObjectFiles.Count(), "deleted file's object removed");
        Assert.IsNull(e.Resolve(@"\a.bin"));
    }

    [TestMethod]
    public async Task GarbageWaitsForBackupsThatMayReferToIt()
    {
        await using var e = await Open(Options(backupsKept: 2));
        long id = WriteFile(e, MetaDb.RootId, "a.bin", RandomNumberGenerator.GetBytes(6_000_000));
        await e.SyncAsync();
        e.Delete(id);
        await e.SyncAsync();
        Assert.AreEqual(1, _store.ObjectFiles.Count(f => !IsBackup(f)));
        e.Create(MetaDb.RootId, "x", true, 0x10);
        await e.SyncAsync();
        Assert.AreEqual(0, _store.ObjectFiles.Count(f => !IsBackup(f)));
        Assert.AreEqual(2, e.Manifest.Backups.Count);
        Assert.AreEqual(2, _store.ObjectFiles.Count(IsBackup));

        bool IsBackup(string f) => e.Manifest.Backups.Any(b => b.Location == "file:" + Path.GetFileName(f));
    }

    [TestMethod]
    public async Task NamespaceOperations()
    {
        await using var e = await Open();
        var a = e.Create(MetaDb.RootId, "A", true, 0x10);
        var b = e.Create(a.Id, "B", true, 0x10);
        long f = WriteFile(e, b.Id, "f.txt", "salom"u8.ToArray());

        Assert.ThrowsExactly<FsException>(() => e.Create(a.Id, "b", true, 0x10), "duplicate (case-insensitive)");
        var ex = Assert.ThrowsExactly<FsException>(() => e.Delete(a.Id));
        Assert.AreEqual(FsError.NotEmpty, ex.Error);
        Assert.ThrowsExactly<FsException>(() => e.Move(a.Id, b.Id, "A", false), "into itself");
        Assert.ThrowsExactly<FsException>(() => e.Create(a.Id, "bad:name", false, 0));

        e.Move(f, MetaDb.RootId, "g.txt", false);
        Assert.AreEqual(f, e.Resolve(@"\g.txt")?.Id);
        Assert.IsNull(e.Resolve(@"\A\B\f.txt"));

        long other = WriteFile(e, MetaDb.RootId, "h.txt", "boshqa"u8.ToArray());
        Assert.ThrowsExactly<FsException>(() => e.Move(other, MetaDb.RootId, "g.txt", false));
        e.Move(other, MetaDb.RootId, "g.txt", replace: true);
        Assert.AreEqual(other, e.Resolve(@"\g.txt")?.Id);
        CollectionAssert.AreEqual("boshqa"u8.ToArray(), ReadAll(e, other));
        Assert.IsNull(e.Get(f), "replaced file is gone");

        e.Move(a.Id, MetaDb.RootId, "a", false);
        Assert.AreEqual("a", e.Get(a.Id)!.Name);

        var names = e.List(MetaDb.RootId).Select(n => n.Name).ToList();
        CollectionAssert.AreEqual(new[] { "a", "g.txt" }, names);
        var page = e.List(MetaDb.RootId, afterKey: "A");
        CollectionAssert.AreEqual(new[] { "g.txt" }, page.Select(n => n.Name).ToList());
    }

    [TestMethod]
    public async Task RestoreOnAnotherPcFromBackup()
    {
        var data = RandomNumberGenerator.GetBytes(2_000_000);
        await using (var e = await Open(Options("pc1", backupsKept: 3)))
        {
            var d = e.Create(MetaDb.RootId, "Rasmlar", true, 0x10);
            WriteFile(e, d.Id, "oila.jpg", data);
            await e.SyncAsync();
            WriteFile(e, d.Id, "oila.jpg", RandomNumberGenerator.GetBytes(10));
            WriteFile(e, d.Id, "yangi.txt", "hali yuborilmagan"u8.ToArray());
        }

        await using var e2 = await Open(Options("pc2", backupsKept: 3));
        var f = e2.Resolve(@"\Rasmlar\oila.jpg");
        Assert.IsNotNull(f);
        CollectionAssert.AreEqual(data, ReadAll(e2, f.Id), "last uploaded version restored");
        Assert.AreEqual(0, e2.GetStatus().PendingFiles);
    }

    [TestMethod]
    public async Task CrashBeforeUploadKeepsLocalChanges()
    {
        var data = RandomNumberGenerator.GetBytes(1_234_567);
        await using (var e = await Open())
            WriteFile(e, MetaDb.RootId, "ish.docx", data);
        await using var e2 = await Open();
        var f = e2.Resolve(@"\ish.docx")!;
        Assert.AreEqual(1, e2.GetStatus().PendingFiles);
        CollectionAssert.AreEqual(data, ReadAll(e2, f.Id));
        await e2.SyncAsync();
        e2.ClearCache(disk: true);
        CollectionAssert.AreEqual(data, ReadAll(e2, f.Id));
    }

    [TestMethod]
    public async Task UnflushedWritesSurviveCrash()
    {
        var data = RandomNumberGenerator.GetBytes(100_000);
        long id;
        await using (var e = await Open())
        {
            var n = e.Create(MetaDb.RootId, "log.txt", false, FileAttrs);
            id = n.Id;
            e.OpenWrite(id);
            e.Write(id, 0, data);
        }
        await using var e2 = await Open();
        CollectionAssert.AreEqual(data, ReadAll(e2, id));
    }

    [TestMethod]
    public async Task WrongKeyIsRejected()
    {
        await Assert.ThrowsExactlyAsync<CryptographicException>(() =>
            DriveEngine.OpenAsync(Options(), _store, KeyVault.NewMasterKey()));
    }

    [TestMethod]
    public async Task FileChangedDuringBigUploadIsNotCommitted()
    {
        await using var e = await Open();
        var v1 = RandomNumberGenerator.GetBytes(6_000_000);
        var v2 = RandomNumberGenerator.GetBytes(6_000_000);
        long id = WriteFile(e, MetaDb.RootId, "x.bin", v1);
        bool once = false;
        _store.BeforeUpload = _ =>
        {
            if (!once) { once = true; WriteFile(e, MetaDb.RootId, "x.bin", v2); }
            return Task.CompletedTask;
        };
        await e.SyncAsync();
        Assert.AreEqual(0, e.GetStatus().PendingFiles, "second round uploaded the new version");
        e.ClearCache(disk: true);
        CollectionAssert.AreEqual(v2, ReadAll(e, id));
    }

    [TestMethod]
    public async Task FileChangedDuringPackUploadIsNotCommitted()
    {
        await using var e = await Open();
        long a = WriteFile(e, MetaDb.RootId, "a.txt", "birinchi"u8.ToArray());
        long b = WriteFile(e, MetaDb.RootId, "b.txt", "ikkinchi"u8.ToArray());
        bool once = false;
        _store.BeforeUpload = _ =>
        {
            if (!once) { once = true; WriteFile(e, MetaDb.RootId, "a.txt", "changed"u8.ToArray()); }
            return Task.CompletedTask;
        };
        await e.SyncAsync();
        Assert.AreEqual(0, e.GetStatus().PendingFiles);
        e.ClearCache(disk: true);
        CollectionAssert.AreEqual("changed"u8.ToArray(), ReadAll(e, a));
        CollectionAssert.AreEqual("ikkinchi"u8.ToArray(), ReadAll(e, b));
    }

    [TestMethod]
    public async Task CorruptedRemoteDataIsDetected()
    {
        await using var e = await Open();
        long id = WriteFile(e, MetaDb.RootId, "c.bin", RandomNumberGenerator.GetBytes(500_000));
        await e.SyncAsync();
        e.ClearCache(disk: true);
        var obj = _store.ObjectFiles.Single();
        var bytes = File.ReadAllBytes(obj);
        bytes[1234] ^= 0xFF;
        File.WriteAllBytes(obj, bytes);
        Assert.ThrowsExactly<IOException>(() => e.Read(id, 0, new byte[100]));
    }

    [TestMethod]
    public async Task ParallelWritersAndReaders()
    {
        await using var e = await Open();
        var datas = Enumerable.Range(0, 16).Select(i => RandomNumberGenerator.GetBytes(300_000 + i * 50_000)).ToArray();
        var ids = new long[datas.Length];
        Parallel.For(0, datas.Length, i => ids[i] = WriteFile(e, MetaDb.RootId, $"p{i}.bin", datas[i]));
        var sync = e.SyncAsync();
        Parallel.For(0, datas.Length, i => CollectionAssert.AreEqual(datas[i], ReadAll(e, ids[i])));
        await sync;
        e.ClearCache(disk: true);
        Parallel.For(0, datas.Length, i => CollectionAssert.AreEqual(datas[i], ReadAll(e, ids[i])));
    }

    [TestMethod]
    public async Task EmptyFile()
    {
        await using var e = await Open();
        long id = WriteFile(e, MetaDb.RootId, "empty.txt", []);
        await e.SyncAsync();
        Assert.AreEqual(0, _store.Uploads);
        Assert.AreEqual(0L, e.Get(id)!.Size);
        Assert.AreEqual(0, e.Read(id, 0, new byte[10]));
    }
}
