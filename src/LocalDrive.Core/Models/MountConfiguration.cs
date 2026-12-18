namespace LocalDrive.Core.Models;

public enum MountStatus
{
    Unmounted = 0,
    Mounting,
    Mounted,
    Reconnecting,
    Unmounting,
    Faulted
}

public sealed class MountConfiguration
{
    public string AccountId { get; init; } = string.Empty;
    public char DriveLetter { get; set; } = 'G';
    public string VolumeName { get; set; } = "LocalDrive Cloud";
    public string CloudRootFolder { get; set; } = string.Empty;
    public string? CustomCacheFolder { get; set; }

    /// <summary>Target VFS cache size in bytes (default 2 GB).</summary>
    public long CacheSizeTargetBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    /// <summary>Minimum physical disk free space protection in bytes (default 10 GB).</summary>
    public long MinFreeDiskSpaceBytes { get; set; } = 10L * 1024 * 1024 * 1024;

    /// <summary>
    /// Defaults to Read-Only mode for initial safety testing until the user explicitly confirms write access.
    /// </summary>
    public bool IsReadOnly { get; set; } = true;

    public bool HasUserConfirmedWriteAccess { get; set; }
    public DateTimeOffset? WriteAccessConfirmedUtc { get; set; }

    public bool AutoMountOnStartup { get; set; }
    public bool AutoReconnect { get; set; } = true;
    public bool PresentAsNetworkDrive { get; set; }
    public int? BandwidthLimitKbps { get; set; }

    public string DriveRootPath => $"{char.ToUpperInvariant(DriveLetter)}:\\";
    public string DriveColon => $"{char.ToUpperInvariant(DriveLetter)}:";
}

public sealed record PendingVfsUploadItem(
    int Id,
    string RelativeName,
    long SizeBytes,
    bool IsUploading,
    int Tries,
    double ExpirySeconds);

public sealed class MountedDriveState
{
    public string AccountId { get; init; } = string.Empty;
    public string AccountDisplayName { get; set; } = string.Empty;
    public char DriveLetter { get; set; }
    public string VolumeName { get; set; } = string.Empty;
    public bool IsReadOnly { get; set; }
    public bool PresentAsNetworkDrive { get; set; }
    public MountStatus Status { get; set; } = MountStatus.Unmounted;
    public int? ProcessId { get; set; }
    public int? RcPort { get; set; }
    public DateTimeOffset? MountedSinceUtc { get; set; }
    public double UploadSpeedBytesPerSec { get; set; }
    public double DownloadSpeedBytesPerSec { get; set; }
    public double CombinedSpeedBytesPerSec { get; set; }
    public long SessionBytesTransferred { get; set; }
    public long VfsDiskCacheBytesUsed { get; set; }
    public int VfsCachedFileCount { get; set; }
    public int UploadsInProgress { get; set; }
    public int UploadsQueued { get; set; }
    public int OpenHandlesInUse { get; set; }
    public int ReconnectAttempts { get; set; }
    public string? LastErrorMessage { get; set; }
    public IReadOnlyList<PendingVfsUploadItem> PendingUploads { get; set; } = Array.Empty<PendingVfsUploadItem>();

    public int TotalPendingUploads => UploadsInProgress + UploadsQueued;
}
