namespace LocalDrive.Core.Models;

public sealed class CloudFileItem
{
    public string Name { get; init; } = string.Empty;
    public string RelativePath { get; init; } = string.Empty;
    public bool IsDirectory { get; init; }
    public long SizeBytes { get; init; }
    public DateTimeOffset ModifiedUtc { get; init; }
    public string MimeType { get; init; } = string.Empty;
    public string? ItemId { get; init; }
    public IReadOnlyDictionary<string, string>? Hashes { get; init; }
    public bool IsPinnedOffline { get; set; }

    public string SizeFormatted => IsDirectory ? "Folder" : ByteFormatter.FormatBytes(SizeBytes);
    public string ModifiedLocalFormatted => ModifiedUtc == DateTimeOffset.MinValue
        ? "—"
        : ModifiedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
}

public enum OfflineSyncStatus
{
    Synced,
    Syncing,
    Outdated,
    Failed
}

public sealed class OfflinePinnedItem
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string AccountId { get; init; } = string.Empty;
    public string AccountDisplayName { get; set; } = string.Empty;
    public string RemoteRelativePath { get; init; } = string.Empty;
    public string LocalOfflineFilePath { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public DateTimeOffset RemoteModifiedUtc { get; set; }
    public DateTimeOffset LastSyncedUtc { get; set; } = DateTimeOffset.UtcNow;
    public OfflineSyncStatus Status { get; set; } = OfflineSyncStatus.Synced;
    public string? LastError { get; set; }
}
