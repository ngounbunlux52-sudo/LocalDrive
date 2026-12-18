using LocalDrive.Core.Models;

namespace LocalDrive.Core.Interfaces;

public sealed record CacheCleanupResult(
    int DeletedFilesCount,
    long FreedBytes,
    int SkippedDirtyOrLockedCount,
    long ProtectedBytes);

public interface ICacheManager
{
    IReadOnlyList<PhysicalDiskSummary> GetAvailablePhysicalDisks(IEnumerable<char>? activeVirtualDrives = null);
    Task<CacheStatistics> InspectCacheAsync(CancellationToken ct = default);
    Task<CacheCleanupResult> CleanupEligibleCacheAsync(long? targetBytesToKeep = null, CancellationToken ct = default);
    Task ChangeCacheDirectoryAsync(string newCacheDirectory, IEnumerable<char> activeVirtualDrives, CancellationToken ct = default);
    Task<IReadOnlyList<OfflinePinnedItem>> GetOfflinePinnedItemsAsync(string? accountId = null, CancellationToken ct = default);
    Task<OfflinePinnedItem> PinFileOfflineAsync(CloudAccount account, CloudFileItem file, IProgress<RcloneProgressSnapshot>? progress = null, CancellationToken ct = default);
    Task UnpinOfflineFileAsync(string pinnedItemId, bool deleteLocalOfflineCopy = true, CancellationToken ct = default);
    Task RefreshOfflinePinnedItemsAsync(CancellationToken ct = default);
}

public interface IFileManagerService
{
    Task<IReadOnlyList<CloudFileItem>> BrowseAsync(CloudAccount account, string relativeFolder, CancellationToken ct = default);
    Task<IReadOnlyList<CloudFileItem>> SearchAsync(CloudAccount account, string relativeFolder, string query, CancellationToken ct = default);
    Task CreateFolderAsync(CloudAccount account, string parentRelativeFolder, string newFolderName, CancellationToken ct = default);
    Task RenameAsync(CloudAccount account, CloudFileItem item, string newName, CancellationToken ct = default);
    Task DeleteAsync(CloudAccount account, CloudFileItem item, CancellationToken ct = default);
    Task<TransferJob> EnqueueUploadAsync(CloudAccount account, string localFilePath, string targetRelativeFolder, CancellationToken ct = default);
    Task<TransferJob> EnqueueDownloadAsync(CloudAccount account, CloudFileItem item, string localDestinationFolder, CancellationToken ct = default);
    Task<TransferJob> EnqueueCopyOrMoveBetweenAccountsAsync(
        CloudAccount sourceAccount,
        CloudFileItem sourceItem,
        CloudAccount destinationAccount,
        string destinationRelativeFolder,
        bool moveAfterVerification,
        CancellationToken ct = default);
    Task<string> OpenCloudFileInWindowsAppAsync(CloudAccount account, CloudFileItem item, char? mountedDriveLetter, CancellationToken ct = default);
    void OpenMountedDriveInExplorer(char driveLetter, string? relativeSubPath = null);
}

public interface ITransferManager : IAsyncDisposable
{
    event EventHandler? TransfersUpdated;
    bool IsQueuePaused { get; }
    double CurrentUploadSpeedBytesPerSec { get; }
    double CurrentDownloadSpeedBytesPerSec { get; }
    IReadOnlyList<TransferJob> GetActiveAndRecentJobs();
    Task InitializeAndRecoverIncompleteJobsAsync(CancellationToken ct = default);
    Task<TransferJob> EnqueueJobAsync(TransferJob job, CancellationToken ct = default);
    Task PauseQueueAsync();
    Task ResumeQueueAsync();
    Task PauseJobAsync(string jobId);
    Task ResumeJobAsync(string jobId);
    Task CancelJobAsync(string jobId);
    Task RetryJobAsync(string jobId);
    Task ClearCompletedHistoryAsync(CancellationToken ct = default);
    Task UpdateRuntimeLimitsAsync(int maxConcurrency, int bandwidthLimitKbps, CancellationToken ct = default);
}

public interface IBackupService : IAsyncDisposable
{
    event EventHandler? BackupsUpdated;
    Task InitializeSchedulerAsync(CancellationToken ct = default);
    Task<IReadOnlyList<BackupJob>> GetBackupJobsAsync(CancellationToken ct = default);
    Task<BackupJob> SaveBackupJobAsync(BackupJob job, CancellationToken ct = default);
    Task DeleteBackupJobAsync(string backupJobId, CancellationToken ct = default);
    Task RunBackupNowAsync(string backupJobId, CancellationToken ct = default);
    Task RestoreBackupAsync(string backupJobId, string? customRestoreTargetFolder = null, CancellationToken ct = default);
}

public interface IUpdateService
{
    string CurrentVersion { get; }
    Task<ReleaseUpdateInfo> CheckForUpdatesAsync(CancellationToken ct = default);
    Task<string> DownloadAndVerifyUpdateAsync(ReleaseUpdateInfo releaseInfo, IProgress<double>? progressPercent = null, CancellationToken ct = default);
    Task LaunchVerifiedInstallerWithRecoveryAsync(string verifiedInstallerPath, CancellationToken ct = default);
}
