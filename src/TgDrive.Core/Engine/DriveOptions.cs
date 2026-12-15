namespace TgDrive.Core.Engine;

public sealed class DriveOptions
{
    public required string DataDir { get; init; }

    public int MaxObjectBlocks { get; init; } = 512;

    public long SmallFileThreshold { get; init; } = 4L << 20;

    public long PackTargetBytes { get; init; } = 64L << 20;

    public TimeSpan UploadDebounce { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan PackMaxWait { get; init; } = TimeSpan.FromSeconds(20);

    public long DiskCacheBytes { get; init; } = 4L << 30;

    public int MemoryCacheBlocks { get; init; } = 32;

    public int ReadAheadBlocks { get; init; } = 8;

    public TimeSpan OpenFileQuiet { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan MetaBackupDelay { get; init; } = TimeSpan.FromSeconds(30);

    public int MetaBackupsKept { get; init; } = 3;

    public TimeSpan GcInterval { get; init; } = TimeSpan.FromSeconds(30);

    public bool BackgroundWork { get; init; } = true;

    public Action<string>? Log { get; init; }
}
