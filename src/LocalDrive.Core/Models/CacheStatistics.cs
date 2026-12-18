namespace LocalDrive.Core.Models;

public sealed record PhysicalDiskSummary(
    string RootPath,
    string VolumeLabel,
    string DriveFormat,
    long TotalBytes,
    long FreeBytes)
{
    public long UsedBytes => Math.Max(0, TotalBytes - FreeBytes);
    public double UsedPercent => TotalBytes > 0 ? Math.Clamp((double)UsedBytes / TotalBytes * 100.0, 0.0, 100.0) : 0.0;
    public string DisplaySummary => $"{RootPath} {(string.IsNullOrWhiteSpace(VolumeLabel) ? "Local Disk" : VolumeLabel)} ({ByteFormatter.FormatBytes(FreeBytes)} free of {ByteFormatter.FormatBytes(TotalBytes)})";
}

public sealed record CachedFileEntry(
    string FullDataPath,
    string? FullMetaPath,
    string RelativePath,
    long DiskBytesUsed,
    DateTimeOffset LastAccessedUtc,
    bool IsDirtyPendingUpload,
    bool IsLockedByOpenHandle);

public sealed class CacheStatistics
{
    public string CacheRootDirectory { get; init; } = string.Empty;
    public string PhysicalDriveRoot { get; init; } = string.Empty;
    public long PhysicalDriveTotalBytes { get; init; }
    public long PhysicalDriveFreeBytes { get; init; }
    public long TargetCacheMaxBytes { get; init; }
    public long MinFreeSpaceProtectionBytes { get; init; }
    public long VfsCacheBytesOnDisk { get; init; }
    public long EvictableCleanBytes { get; init; }
    public long ProtectedDirtyUploadBytes { get; init; }
    public long OfflinePinnedCopiesBytes { get; init; }
    public int TotalCachedFiles { get; init; }
    public int DirtyPendingUploadFiles { get; init; }
    public int OfflinePinnedFilesCount { get; init; }
    public bool IsLowDiskSpaceWarning { get; init; }
    public bool IsCriticalDiskSpaceAlert { get; init; }
    public string? AlertMessage { get; init; }
    public DateTimeOffset SampledUtc { get; init; } = DateTimeOffset.UtcNow;

    public long TotalLocalFootprintBytes => VfsCacheBytesOnDisk + OfflinePinnedCopiesBytes;
}
