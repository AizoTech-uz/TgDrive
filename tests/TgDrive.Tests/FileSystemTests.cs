using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Fsp;
using TgDrive.App;
using TgDrive.Core.Crypto;
using TgDrive.Core.Engine;
using TgDrive.Core.Storage;
using FileInfo = Fsp.Interop.FileInfo;

namespace TgDrive.Tests;

[TestClass]
public sealed class FileSystemTests
{
    private const uint FILE_DIRECTORY_FILE = 1;
    private const uint FILE_WRITE_DATA = 2;
    private string _root = "";

    [TestInitialize]
    public void Init() => _root = Path.Combine(Path.GetTempPath(), "tgdrive-fs-tests", Guid.NewGuid().ToString("N"));

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private async Task<(DriveEngine, TgFileSystem)> Open()
    {
        var store = new LocalObjectStore(Path.Combine(_root, "remote"));
        var key = KeyVault.NewMasterKey();
        await DriveEngine.InitializeAsync(store, key, "password12345");
        var e = await DriveEngine.OpenAsync(new DriveOptions
        {
            DataDir = Path.Combine(_root, "data"), BackgroundWork = false, UploadDebounce = TimeSpan.Zero, MetaBackupsKept = 0,
        }, store, key);
        return (e, new TgFileSystem(e, "Telegram", _ => { }));
    }

    private static object Create(TgFileSystem fs, string path, bool dir = false)
    {
        int st = fs.Create(path, dir ? FILE_DIRECTORY_FILE : 0, FILE_WRITE_DATA, dir ? 0x10u : 0x20u, null!, 0,
            out var node, out _, out _, out _);
        Assert.AreEqual(FileSystemBase.STATUS_SUCCESS, st, "create " + path);
        return node;
    }

    private static object OpenPath(TgFileSystem fs, string path, out string normalized)
    {
        int st = fs.Open(path, 0, 0, out var node, out _, out _, out normalized);
        Assert.AreEqual(FileSystemBase.STATUS_SUCCESS, st, "open " + path);
        return node;
    }

    private static void Write(TgFileSystem fs, object node, byte[] data)
    {
        var mem = Marshal.AllocHGlobal(65536);
        try
        {
            for (int off = 0; off < data.Length; off += 65536)
            {
                int len = Math.Min(65536, data.Length - off);
                Marshal.Copy(data, off, mem, len);
                Assert.AreEqual(0, fs.Write(node, node, mem, (ulong)off, (uint)len, false, false, out var done, out _));
                Assert.AreEqual((uint)len, done);
            }
        }
        finally { Marshal.FreeHGlobal(mem); }
    }

    private static byte[] Read(TgFileSystem fs, object node, int size)
    {
        var result = new byte[size];
        var mem = Marshal.AllocHGlobal(65536);
        try
        {
            int off = 0;
            while (true)
            {
                int st = fs.Read(node, node, mem, (ulong)off, 65536, out var n);
                if (st == FileSystemBase.STATUS_END_OF_FILE) break;
                Assert.AreEqual(0, st);
                Marshal.Copy(mem, result, off, (int)n);
                off += (int)n;
            }
            Assert.AreEqual(size, off);
        }
        finally { Marshal.FreeHGlobal(mem); }
        return result;
    }

    private static List<string> List(TgFileSystem fs, object dir)
    {
        var names = new List<string>();
        object ctx = null!;
        while (fs.ReadDirectoryEntry(dir, dir, null!, null!, ref ctx, out var name, out _)) names.Add(name);
        return names;
    }

    [TestMethod]
    public async Task ExplorerLikeCopyRenameListDelete()
    {
        var (e, fs) = await Open();
        await using var engineScope = e;
        byte[] sd = [];
        Assert.AreEqual(FileSystemBase.STATUS_OBJECT_NAME_NOT_FOUND, fs.GetSecurityByName(@"\Hujjatlar", out _, ref sd));
        Assert.AreEqual(FileSystemBase.STATUS_OBJECT_PATH_NOT_FOUND, fs.GetSecurityByName(@"\missing\file.txt", out _, ref sd));

        var dir = Create(fs, @"\Hujjatlar", dir: true);
        fs.Close(dir, dir);

        var data = RandomNumberGenerator.GetBytes(1_500_000);
        var f = Create(fs, @"\Hujjatlar\Hisobot.pdf");
        Write(fs, f, data);
        fs.Cleanup(f, f, @"\Hujjatlar\Hisobot.pdf", 0);
        fs.Close(f, f);
        Assert.AreEqual(1, e.GetStatus().PendingFiles);

        await e.SyncAsync();
        e.ClearCache(disk: true);

        var g = OpenPath(fs, @"\HUJJATLAR\hisobot.PDF", out var norm);
        Assert.AreEqual(@"\Hujjatlar\Hisobot.pdf", norm, "case-normalized name");
        Assert.AreEqual(0, fs.GetFileInfo(g, g, out FileInfo info));
        Assert.AreEqual((ulong)data.Length, info.FileSize);
        CollectionAssert.AreEqual(data, Read(fs, g, data.Length));
        fs.Close(g, g);

        var d = OpenPath(fs, @"\Hujjatlar", out _);
        CollectionAssert.AreEqual(new[] { ".", "..", "Hisobot.pdf" }, List(fs, d));
        Assert.AreEqual(FileSystemBase.STATUS_DIRECTORY_NOT_EMPTY, fs.CanDelete(d, d, @"\Hujjatlar"));

        var h = OpenPath(fs, @"\Hujjatlar\Hisobot.pdf", out _);
        Assert.AreEqual(0, fs.Rename(h, h, @"\Hujjatlar\Hisobot.pdf", @"\Hisobot-2026.pdf", false));
        Assert.AreEqual(0, fs.CanDelete(d, d, @"\Hujjatlar"));
        fs.Cleanup(d, d, @"\Hujjatlar", FileSystemBase.CleanupDelete);
        fs.Close(d, d);

        var root = OpenPath(fs, @"\", out _);
        CollectionAssert.AreEqual(new[] { "Hisobot-2026.pdf" }, List(fs, root));

        Assert.AreEqual(0, fs.CanDelete(h, h, @"\Hisobot-2026.pdf"));
        fs.Cleanup(h, h, @"\Hisobot-2026.pdf", FileSystemBase.CleanupDelete);
        fs.Close(h, h);
        Assert.HasCount(0, List(fs, root));

        Assert.AreEqual(0, fs.GetVolumeInfo(out var vi));
        Assert.IsGreaterThan(0UL, vi.FreeSize);
    }

    [TestMethod]
    public async Task OverwriteAndConstrainedPagingWrite()
    {
        var (e, fs) = await Open();
        await using var engineScope = e;
        var f = Create(fs, @"\a.txt");
        Write(fs, f, "eski matn uzunroq"u8.ToArray());
        fs.Close(f, f);
        await e.SyncAsync();

        var g = OpenPath(fs, @"\a.txt", out _);
        Assert.AreEqual(0, fs.Overwrite(g, g, 0x20, false, 0, out var info));
        Assert.AreEqual(0UL, info.FileSize);
        Write(fs, g, "yangi"u8.ToArray());
        var mem = Marshal.AllocHGlobal(16);
        try
        {
            Assert.AreEqual(0, fs.Write(g, g, mem, 3, 16, false, true, out var n, out info));
            Assert.AreEqual(2u, n);
            Assert.AreEqual(5UL, info.FileSize);
        }
        finally { Marshal.FreeHGlobal(mem); }
        fs.Close(g, g);
        await e.SyncAsync();
        e.ClearCache(disk: true);
        var h = OpenPath(fs, @"\a.txt", out _);
        Assert.AreEqual(5, Read(fs, h, 5).Length);
        Assert.AreEqual(0, e.GetStatus().PendingFiles);
    }
}
