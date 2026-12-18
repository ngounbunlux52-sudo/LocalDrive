using LocalDrive.Core.Models;

namespace LocalDrive.Core.Interfaces;

public sealed record RcloneCommandResult(
    int ExitCode,
    string StandardOutput,
    string StandardError)
{
    public bool IsSuccess => ExitCode == 0;
}

public sealed record RcloneProgressSnapshot(
    long TransferredBytes,
    long TotalBytes,
    double SpeedBytesPerSec,
    long? EtaSeconds);

public interface IRcloneClient
{
    string ResolveExecutablePath();
    Task<string?> GetVersionAsync(CancellationToken ct = default);
    Task EnsureEncryptedConfigInitializedAsync(CancellationToken ct = default);
    Task CreateOrUpdateRemoteAsync(
        string remoteName,
        string backendType,
        IReadOnlyDictionary<string, string> parameters,
        bool triggerInteractiveOAuth = false,
        bool autoOpenBrowser = true,
        Action<string>? onOAuthSignInUrlReady = null,
        CancellationToken ct = default);
    Task ReauthorizeRemoteInteractiveAsync(
        string remoteName,
        bool autoOpenBrowser = true,
        Action<string>? onOAuthSignInUrlReady = null,
        CancellationToken ct = default);
    Task DeleteRemoteAsync(string remoteName, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListConfiguredRemotesAsync(CancellationToken ct = default);
    Task<StorageQuotaInfo> GetAboutQuotaAsync(string remoteSpec, string quotaGroupHint, CancellationToken ct = default);
    Task<(bool IsReachable, string Message)> TestConnectivityAsync(string remoteSpec, CancellationToken ct = default);
    Task<IReadOnlyList<CloudFileItem>> ListDirectoryAsync(string remoteSpec, bool recursive = false, CancellationToken ct = default);
    Task CreateDirectoryAsync(string remoteSpec, CancellationToken ct = default);
    Task RenameOrMoveItemAsync(string sourceSpec, string destinationSpec, bool isDirectory, CancellationToken ct = default);
    Task DeleteItemAsync(string targetSpec, bool isDirectory, CancellationToken ct = default);
    Task CopyWithProgressAsync(
        string sourceSpec,
        string destinationSpec,
        bool isSingleFile,
        int concurrency,
        int bandwidthLimitKbps,
        double tpsLimit,
        int maxRetries,
        IProgress<RcloneProgressSnapshot>? progress = null,
        CancellationToken ct = default);
    Task<bool> VerifyMatchingAsync(string sourceSpec, string destinationSpec, bool isSingleFile, CancellationToken ct = default);
    Task<bool?> HasStoredRefreshTokenAsync(string remoteName, CancellationToken ct = default);
}

public sealed record RcCoreStats(
    long TotalBytesTransferred,
    double SpeedBytesPerSec,
    int ActiveTransfers,
    int Errors);

public sealed record RcVfsStats(
    long DiskCacheBytesUsed,
    int CachedFiles,
    int UploadsInProgress,
    int UploadsQueued,
    int OpenHandlesInUse,
    int ErroredFiles,
    bool OutOfSpace);

public interface IRcloneRcClient
{
    Task<RcCoreStats?> GetCoreStatsAsync(int port, string username, string password, CancellationToken ct = default);
    Task<RcVfsStats?> GetVfsStatsAsync(int port, string username, string password, CancellationToken ct = default);
    Task<IReadOnlyList<PendingVfsUploadItem>> GetVfsUploadQueueAsync(int port, string username, string password, CancellationToken ct = default);
    Task ExpediteVfsQueueUploadsAsync(int port, string username, string password, CancellationToken ct = default);
    Task SetBandwidthLimitAsync(int port, string username, string password, int kbps, CancellationToken ct = default);
    Task<bool> RequestCleanQuitAsync(int port, string username, string password, CancellationToken ct = default);
}

public interface IDependencyManager
{
    Task<DependencyStatus> CheckDependenciesAsync(CancellationToken ct = default);
    Task<DependencyStatus> InstallMissingDependenciesAsync(IProgress<DependencyInstallProgress>? progress = null, CancellationToken ct = default);
}

public interface IAccountService
{
    event EventHandler? AccountsChanged;
    IReadOnlyList<CloudProviderDefinition> GetSupportedProviders();
    Task<IReadOnlyList<CloudAccount>> GetAccountsAsync(CancellationToken ct = default);
    Task<CloudAccount?> GetAccountByIdAsync(string accountId, CancellationToken ct = default);
    Task<CloudAccount> ConnectAccountAsync(
        CloudProviderType providerType,
        string displayName,
        string defaultRootFolder,
        bool createDedicatedTestFolder,
        string? customClientId,
        string? customClientSecret,
        IReadOnlyDictionary<string, string>? extraOptions,
        CancellationToken ct = default,
        bool autoOpenBrowser = true,
        string? manualPastedOAuthToken = null,
        Action<string>? onOAuthSignInUrlReady = null,
        bool allowSharedOAuthClient = false);
    Task RenameAccountAsync(string accountId, string newDisplayName, CancellationToken ct = default);
    Task UpdateDefaultRootFolderAsync(string accountId, string rootFolder, CancellationToken ct = default);
    Task ReauthenticateAccountAsync(
        string accountId,
        CancellationToken ct = default,
        bool autoOpenBrowser = true,
        Action<string>? onOAuthSignInUrlReady = null);
    Task<(bool Success, string Message)> TestAndRefreshAccountAsync(string accountId, CancellationToken ct = default);
    Task RefreshAllQuotasAsync(CancellationToken ct = default);
    Task DisconnectAccountAsync(string accountId, CancellationToken ct = default);
}

public interface IMountManager : IAsyncDisposable
{
    event EventHandler? MountStatesChanged;
    IReadOnlyList<MountedDriveState> GetActiveStates();
    MountedDriveState GetDriveState(string accountId);
    Task<IReadOnlyList<MountConfiguration>> GetConfigurationsAsync(CancellationToken ct = default);
    Task<MountConfiguration> GetOrCreateConfigurationAsync(CloudAccount account, CancellationToken ct = default);
    Task SaveConfigurationAsync(MountConfiguration config, CancellationToken ct = default);
    Task<MountedDriveState> MountAsync(string accountId, CancellationToken ct = default);
    Task UnmountAsync(string accountId, bool flushPendingUploadsFirst = true, bool forceIfOpenFiles = false, CancellationToken ct = default);
    Task MountAllConfiguredAsync(bool startupAutoMountOnly = false, CancellationToken ct = default);
    Task UnmountAllAsync(bool flushPendingUploadsFirst = true, CancellationToken ct = default);
    Task<IReadOnlyList<PendingVfsUploadItem>> GetAllPendingUploadsAsync(CancellationToken ct = default);
}
