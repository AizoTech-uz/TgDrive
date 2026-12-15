using System.Security.AccessControl;
using System.Security.Principal;
using Fsp;
using TgDrive.Core.Engine;
using TgDrive.Core.Meta;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace TgDrive.App;

internal sealed class TgFileSystem(DriveEngine engine, string label, Action<string> log) : FileSystemBase
{
    private const uint FILE_DIRECTORY_FILE = 0x00000001;
    private const uint ATTR_DIRECTORY = 0x10;
    private const uint ATTR_ARCHIVE = 0x20;
    private const uint ATTR_NORMAL = 0x80;
    private const uint INVALID_FILE_ATTRIBUTES = 0xFFFFFFFF;
    private const ulong VolumeSize = 100UL << 40;

    private readonly byte[] _sd = BuildSecurityDescriptor();

    private sealed class Handle(long id, bool isDir)
    {
        public readonly long Id = id;
        public readonly bool IsDir = isDir;
        public bool Writer;
    }

    private sealed class DirListing
    {
        public readonly List<(string Name, FileInfo Info)> Entries = [];
        public int Index;
    }

    private static byte[] BuildSecurityDescriptor()
    {
        var sid = WindowsIdentity.GetCurrent().User!.Value;
        var sd = new RawSecurityDescriptor($"O:{sid}G:{sid}D:P(A;;FA;;;SY)(A;;FA;;;BA)(A;;FA;;;{sid})");
        var bytes = new byte[sd.BinaryLength];
        sd.GetBinaryForm(bytes, 0);
        return bytes;
    }

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = 4096;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = true;
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        host.VolumeSerialNumber = 0x7E1E_D21E;
        host.FileSystemName = "TgDrive";
        return STATUS_SUCCESS;
    }

    public override int ExceptionHandler(Exception ex)
    {
        switch (ex)
        {
            case FsException fe:
                return fe.Error switch
                {
                    FsError.NotFound => STATUS_OBJECT_NAME_NOT_FOUND,
                    FsError.Exists => STATUS_OBJECT_NAME_COLLISION,
                    FsError.NotEmpty => STATUS_DIRECTORY_NOT_EMPTY,
                    FsError.NotADirectory => STATUS_NOT_A_DIRECTORY,
                    FsError.IsADirectory => STATUS_FILE_IS_A_DIRECTORY,
                    FsError.InvalidName => STATUS_OBJECT_NAME_INVALID,
                    _ => STATUS_UNEXPECTED_IO_ERROR,
                };
            default:
                log($"error: {ex.GetType().Name}: {ex.Message}");
                return STATUS_UNEXPECTED_IO_ERROR;
        }
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        var used = (ulong)Math.Max(0, engine.Db.Totals().Bytes);
        volumeInfo.TotalSize = VolumeSize;
        volumeInfo.FreeSize = VolumeSize > used ? VolumeSize - used : 0;
        volumeInfo.SetVolumeLabel(label);
        return STATUS_SUCCESS;
    }

    private NodeRow? Resolve(string path, out string normalized, out int status)
    {
        var node = engine.Get(MetaDb.RootId)!;
        var parts = path.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < parts.Length; i++)
        {
            if (!node.IsDir)
            {
                normalized = path;
                status = STATUS_OBJECT_PATH_NOT_FOUND;
                return null;
            }
            var next = engine.Lookup(node.Id, parts[i]);
            if (next is null)
            {
                normalized = path;
                status = i == parts.Length - 1 ? STATUS_OBJECT_NAME_NOT_FOUND : STATUS_OBJECT_PATH_NOT_FOUND;
                return null;
            }
            sb.Append('\\').Append(next.Name);
            node = next;
        }
        normalized = parts.Length == 0 ? "\\" : sb.ToString();
        status = STATUS_SUCCESS;
        return node;
    }

    private static (string Parent, string Leaf) Split(string path)
    {
        int i = path.LastIndexOf('\\');
        return (i <= 0 ? "\\" : path[..i], path[(i + 1)..]);
    }

    private static FileInfo Info(NodeRow n)
    {
        var fi = default(FileInfo);
        uint attrs = n.IsDir ? (n.Attrs | ATTR_DIRECTORY) & ~ATTR_NORMAL : n.Attrs & ~ATTR_DIRECTORY;
        if (!n.IsDir && attrs == 0) attrs = ATTR_NORMAL;
        fi.FileAttributes = attrs;
        fi.ReparseTag = 0;
        fi.FileSize = n.IsDir ? 0 : (ulong)n.Size;
        fi.AllocationSize = (fi.FileSize + 4095) / 4096 * 4096;
        fi.CreationTime = (ulong)n.CTime;
        fi.LastAccessTime = (ulong)n.ATime;
        fi.LastWriteTime = (ulong)n.MTime;
        fi.ChangeTime = (ulong)n.MTime;
        fi.IndexNumber = (ulong)n.Id;
        fi.HardLinks = 0;
        return fi;
    }

    private FileInfo InfoOf(long id) => Info(engine.Get(id) ?? throw new FsException(FsError.NotFound));

    private void EnsureWriter(Handle h)
    {
        if (h.Writer) return;
        engine.OpenWrite(h.Id);
        h.Writer = true;
    }

    public override int GetSecurityByName(string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        var n = Resolve(fileName, out _, out int status);
        if (n is null)
        {
            fileAttributes = 0;
            return status;
        }
        fileAttributes = Info(n).FileAttributes;
        if (securityDescriptor is not null) securityDescriptor = _sd;
        return STATUS_SUCCESS;
    }

    public override int GetSecurity(object fileNode, object fileDesc, ref byte[] securityDescriptor)
    {
        securityDescriptor = _sd;
        return STATUS_SUCCESS;
    }

    public override int SetSecurity(object fileNode, object fileDesc, AccessControlSections sections, byte[] securityDescriptor) =>
        STATUS_SUCCESS;

    public override int Create(string fileName, uint createOptions, uint grantedAccess, uint fileAttributes,
        byte[] securityDescriptor, ulong allocationSize, out object fileNode, out object fileDesc,
        out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = default!; fileDesc = default!; fileInfo = default; normalizedName = default!;
        var (parentPath, leaf) = Split(fileName);
        var parent = Resolve(parentPath, out var parentNorm, out _);
        if (parent is null || !parent.IsDir) return STATUS_OBJECT_PATH_NOT_FOUND;
        bool isDir = (createOptions & FILE_DIRECTORY_FILE) != 0;
        uint attrs = isDir ? fileAttributes | ATTR_DIRECTORY : fileAttributes & ~ATTR_DIRECTORY;
        var node = engine.Create(parent.Id, leaf, isDir, attrs);
        var h = new Handle(node.Id, isDir);
        fileNode = h;
        fileDesc = h;
        fileInfo = Info(node);
        normalizedName = (parentNorm == "\\" ? "" : parentNorm) + "\\" + node.Name;
        return STATUS_SUCCESS;
    }

    public override int Open(string fileName, uint createOptions, uint grantedAccess, out object fileNode,
        out object fileDesc, out FileInfo fileInfo, out string normalizedName)
    {
        fileNode = default!; fileDesc = default!; fileInfo = default;
        var n = Resolve(fileName, out normalizedName, out int status);
        if (n is null) return status;
        var h = new Handle(n.Id, n.IsDir);
        fileNode = h;
        fileDesc = h;
        fileInfo = Info(n);
        return STATUS_SUCCESS;
    }

    public override int Overwrite(object fileNode, object fileDesc, uint fileAttributes, bool replaceFileAttributes,
        ulong allocationSize, out FileInfo fileInfo)
    {
        var h = (Handle)fileNode;
        EnsureWriter(h);
        engine.SetSize(h.Id, 0);
        var cur = engine.Get(h.Id) ?? throw new FsException(FsError.NotFound);
        uint attrs = replaceFileAttributes ? fileAttributes | ATTR_ARCHIVE : cur.Attrs | fileAttributes | ATTR_ARCHIVE;
        long now = MetaDb.Now();
        engine.SetInfo(h.Id, attrs & ~ATTR_DIRECTORY, null, now, now);
        fileInfo = InfoOf(h.Id);
        return STATUS_SUCCESS;
    }

    public override void Cleanup(object fileNode, object fileDesc, string fileName, uint flags)
    {
        var h = (Handle)fileNode;
        try
        {
            if ((flags & CleanupDelete) != 0)
            {
                engine.Delete(h.Id);
                return;
            }
            if ((flags & CleanupSetArchiveBit) != 0 && !h.IsDir)
            {
                var n = engine.Get(h.Id);
                if (n is not null) engine.SetInfo(h.Id, n.Attrs | ATTR_ARCHIVE, null, null, null);
            }
            if (h.Writer)
            {
                h.Writer = false;
                engine.CloseWrite(h.Id);
            }
        }
        catch (Exception ex) { log($"cleanup {fileName}: {ex.Message}"); }
    }

    public override void Close(object fileNode, object fileDesc)
    {
        var h = (Handle)fileNode;
        if (!h.Writer) return;
        h.Writer = false;
        try { engine.CloseWrite(h.Id); }
        catch (Exception ex) { log($"close {h.Id}: {ex.Message}"); }
    }

    public override unsafe int Read(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length,
        out uint bytesTransferred)
    {
        var h = (Handle)fileNode;
        int n = engine.Read(h.Id, (long)offset, new Span<byte>((void*)buffer, (int)length));
        bytesTransferred = (uint)n;
        return n == 0 && length > 0 ? STATUS_END_OF_FILE : STATUS_SUCCESS;
    }

    public override unsafe int Write(object fileNode, object fileDesc, IntPtr buffer, ulong offset, uint length,
        bool writeToEndOfFile, bool constrainedIo, out uint bytesTransferred, out FileInfo fileInfo)
    {
        var h = (Handle)fileNode;
        EnsureWriter(h);
        long size = engine.Get(h.Id)?.Size ?? throw new FsException(FsError.NotFound);
        if (constrainedIo)
        {
            if ((long)offset >= size)
            {
                bytesTransferred = 0;
                fileInfo = InfoOf(h.Id);
                return STATUS_SUCCESS;
            }
            if ((long)offset + length > size) length = (uint)(size - (long)offset);
        }
        if (writeToEndOfFile) offset = (ulong)size;
        engine.Write(h.Id, (long)offset, new ReadOnlySpan<byte>((void*)buffer, (int)length));
        bytesTransferred = length;
        fileInfo = InfoOf(h.Id);
        return STATUS_SUCCESS;
    }

    public override int Flush(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = default;
        if (fileNode is not Handle h) return STATUS_SUCCESS;
        engine.Flush(h.Id);
        fileInfo = InfoOf(h.Id);
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object fileNode, object fileDesc, out FileInfo fileInfo)
    {
        fileInfo = InfoOf(((Handle)fileNode).Id);
        return STATUS_SUCCESS;
    }

    public override int SetBasicInfo(object fileNode, object fileDesc, uint fileAttributes, ulong creationTime,
        ulong lastAccessTime, ulong lastWriteTime, ulong changeTime, out FileInfo fileInfo)
    {
        var h = (Handle)fileNode;
        uint? attrs = fileAttributes == INVALID_FILE_ATTRIBUTES ? null
            : h.IsDir ? fileAttributes | ATTR_DIRECTORY : fileAttributes & ~ATTR_DIRECTORY;
        engine.SetInfo(h.Id, attrs,
            creationTime == 0 ? null : (long)creationTime,
            lastWriteTime == 0 ? null : (long)lastWriteTime,
            lastAccessTime == 0 ? null : (long)lastAccessTime);
        fileInfo = InfoOf(h.Id);
        return STATUS_SUCCESS;
    }

    public override int SetFileSize(object fileNode, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        var h = (Handle)fileNode;
        long size = engine.Get(h.Id)?.Size ?? throw new FsException(FsError.NotFound);
        if (!setAllocationSize || (long)newSize < size)
        {
            if ((long)newSize != size)
            {
                EnsureWriter(h);
                engine.SetSize(h.Id, (long)newSize);
            }
        }
        fileInfo = InfoOf(h.Id);
        return STATUS_SUCCESS;
    }

    public override int CanDelete(object fileNode, object fileDesc, string fileName)
    {
        var h = (Handle)fileNode;
        if (h.Id == MetaDb.RootId) return STATUS_ACCESS_DENIED;
        return h.IsDir && engine.Db.HasChildren(h.Id) ? STATUS_DIRECTORY_NOT_EMPTY : STATUS_SUCCESS;
    }

    public override int Rename(object fileNode, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
    {
        var h = (Handle)fileNode;
        var (parentPath, leaf) = Split(newFileName);
        var parent = Resolve(parentPath, out _, out _);
        if (parent is null || !parent.IsDir) return STATUS_OBJECT_PATH_NOT_FOUND;
        try
        {
            engine.Move(h.Id, parent.Id, leaf, replaceIfExists);
        }
        catch (FsException ex) when (ex.Error == FsError.IsADirectory) { return STATUS_ACCESS_DENIED; }
        return STATUS_SUCCESS;
    }

    public override bool ReadDirectoryEntry(object fileNode, object fileDesc, string pattern, string marker,
        ref object context, out string fileName, out FileInfo fileInfo)
    {
        var h = (Handle)fileNode;
        if (context is not DirListing list)
        {
            list = new DirListing();
            var self = engine.Get(h.Id) ?? throw new FsException(FsError.NotFound);
            bool root = h.Id == MetaDb.RootId;
            string? after = null;
            if (!root && marker is null) list.Entries.Add((".", Info(self)));
            if (!root && marker is null or ".")
                list.Entries.Add(("..", Info(engine.Get(self.Parent) ?? self)));
            if (marker is not null and not "." and not "..") after = MetaDb.NameKey(marker);
            foreach (var c in engine.List(h.Id, after)) list.Entries.Add((c.Name, Info(c)));
            context = list;
        }
        if (list.Index < list.Entries.Count)
        {
            (fileName, fileInfo) = list.Entries[list.Index++];
            return true;
        }
        fileName = default!;
        fileInfo = default;
        return false;
    }

    public override int GetDirInfoByName(object fileNode, object fileDesc, string fileName, out string normalizedName,
        out FileInfo fileInfo)
    {
        var h = (Handle)fileNode;
        var n = engine.Lookup(h.Id, fileName);
        if (n is null)
        {
            normalizedName = default!;
            fileInfo = default;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }
        normalizedName = n.Name;
        fileInfo = Info(n);
        return STATUS_SUCCESS;
    }
}
