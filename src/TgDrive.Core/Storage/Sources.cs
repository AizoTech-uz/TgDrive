using Microsoft.Win32.SafeHandles;
using TgDrive.Core.Crypto;

namespace TgDrive.Core.Storage;

public interface IPlainSource
{
    long Length { get; }
    void Read(long offset, Span<byte> dest);
}

public interface ICipherSource
{
    long CipherLength { get; }
    long BlockCount { get; }
    int ReadBlock(long index, Span<byte> dest);
}

public sealed class MemorySource(byte[] data, int offset = 0, int length = -1) : IPlainSource
{
    private readonly int _length = length < 0 ? data.Length - offset : length;
    public long Length => _length;

    public void Read(long off, Span<byte> dest)
    {
        if (off < 0 || off + dest.Length > _length) throw new ArgumentOutOfRangeException(nameof(off));
        data.AsSpan(offset + (int)off, dest.Length).CopyTo(dest);
    }
}

public sealed class FileRangeSource(SafeFileHandle handle, long start, long length) : IPlainSource
{
    public long Length => length;

    public void Read(long off, Span<byte> dest)
    {
        if (off < 0 || off + dest.Length > length) throw new ArgumentOutOfRangeException(nameof(off));
        long pos = start + off;
        while (dest.Length > 0)
        {
            int n = RandomAccess.Read(handle, dest, pos);
            if (n <= 0) throw new EndOfStreamException("staging file is shorter than expected");
            dest = dest[n..];
            pos += n;
        }
    }
}

public sealed class EncryptedSource(byte[] objectKey, byte[] salt, IPlainSource plain) : ICipherSource
{
    public long CipherLength => BlockCrypto.CipherSize(plain.Length);
    public long BlockCount => BlockCrypto.BlockCount(plain.Length);

    public int ReadBlock(long index, Span<byte> dest)
    {
        if (index < 0 || index >= BlockCount) throw new ArgumentOutOfRangeException(nameof(index));
        int len = BlockCrypto.PlainBlockLength(plain.Length, index);
        var buf = System.Buffers.ArrayPool<byte>.Shared.Rent(len);
        try
        {
            plain.Read(index * BlockCrypto.PlainBlockSize, buf.AsSpan(0, len));
            BlockCrypto.EncryptBlock(objectKey, salt, index, buf.AsSpan(0, len), dest);
        }
        finally { System.Buffers.ArrayPool<byte>.Shared.Return(buf); }
        return len + BlockCrypto.TagSize;
    }
}
