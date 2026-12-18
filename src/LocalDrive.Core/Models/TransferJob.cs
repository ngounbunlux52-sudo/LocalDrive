namespace LocalDrive.Core.Models;

public enum TransferDirection
{
    Upload,
    Download,
    CloudToCloudCopy,
    CloudToCloudVerifiedMove,
    OfflinePinSync,
    BackupCopy,
    BackupRestore
}

public enum TransferStatus
{
    Queued,
    InProgress,
    Verifying,
    Paused,
    Completed,
    Failed,
    Canceled
}

public sealed class TransferJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string FileName { get; init; } = string.Empty;
    public string SourceDisplay { get; init; } = string.Empty;
    public string DestinationDisplay { get; init; } = string.Empty;
    public string SourceRcloneSpec { get; init; } = string.Empty;
    public string DestinationRcloneSpec { get; init; } = string.Empty;
    public string? SourceAccountId { get; init; }
    public string? DestinationAccountId { get; init; }
    public TransferDirection Direction { get; init; }
    public bool DeleteSourceAfterVerification { get; init; }
    public long TotalBytes { get; set; }
    public long TransferredBytes { get; set; }
    public double SpeedBytesPerSec { get; set; }
    public long? EtaSeconds { get; set; }
    public TransferStatus Status { get; set; } = TransferStatus.Queued;
    public int AttemptCount { get; set; }
    public string? ErrorMessage { get; set; }
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedUtc { get; set; }

    public double ProgressPercent => TotalBytes > 0
        ? Math.Clamp((double)TransferredBytes / TotalBytes * 100.0, 0.0, 100.0)
        : (Status == TransferStatus.Completed ? 100.0 : 0.0);

    public string SizeFormatted => TotalBytes > 0 ? ByteFormatter.FormatBytes(TotalBytes) : "Calculating…";
    public string SpeedFormatted => Status == TransferStatus.InProgress ? ByteFormatter.FormatSpeed(SpeedBytesPerSec) : "—";
    public string EtaFormatted => Status == TransferStatus.InProgress ? ByteFormatter.FormatEta(EtaSeconds) : "—";
}

public enum BackupDirection
{
    LocalToCloud,
    CloudToExternalDrive
}

public enum BackupScheduleKind
{
    ManualOnly,
    Hourly,
    Every6Hours,
    Daily,
    Weekly
}

public enum BackupRunStatus
{
    Idle,
    Running,
    Verifying,
    Succeeded,
    Failed
}

public sealed class BackupJob
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = string.Empty;
    public BackupDirection Direction { get; set; } = BackupDirection.LocalToCloud;
    public string AccountId { get; set; } = string.Empty;
    public string LocalFolderPath { get; set; } = string.Empty;
    public string CloudFolderPath { get; set; } = string.Empty;
    public BackupScheduleKind Schedule { get; set; } = BackupScheduleKind.ManualOnly;
    public bool VerifyIntegrityAfterCopy { get; set; } = true;
    public bool IsEnabled { get; set; } = true;
    public BackupRunStatus LastStatus { get; set; } = BackupRunStatus.Idle;
    public double CurrentProgressPercent { get; set; }
    public string LastSummaryMessage { get; set; } = "Never run";
    public DateTimeOffset? LastRunUtc { get; set; }
    public DateTimeOffset? NextScheduledRunUtc { get; set; }
}
