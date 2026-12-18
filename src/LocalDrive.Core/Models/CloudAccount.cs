namespace LocalDrive.Core.Models;

public enum AccountConnectionStatus
{
    Unknown,
    Connected,
    Testing,
    TokenExpired,
    AuthenticationRequired,
    RateLimited,
    NetworkUnreachable,
    Error
}

public sealed class CloudAccount
{
    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public string DisplayName { get; set; } = string.Empty;
    public string RcloneRemoteName { get; init; } = string.Empty;
    public CloudProviderType ProviderType { get; init; } = CloudProviderType.GoogleDrive;
    public string RcloneBackendType { get; init; } = "drive";
    public string ProviderDisplayName { get; init; } = "Google Drive";
    public string AccountEmailOrIdentity { get; set; } = string.Empty;
    public string DefaultRootFolder { get; set; } = string.Empty;
    public bool UsesCustomOAuthClient { get; set; }
    public bool UseSandboxTestFolderFirst { get; set; }
    public AccountConnectionStatus ConnectionStatus { get; set; } = AccountConnectionStatus.Unknown;
    public string StatusMessage { get; set; } = "Not tested yet";
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastVerifiedUtc { get; set; }
    public StorageQuotaInfo? Quota { get; set; }

    public string BuildRemotePath(string? subPath = null)
    {
        var baseFolder = DefaultRootFolder?.Trim().Trim('/', '\\') ?? string.Empty;
        var child = subPath?.Trim().Trim('/', '\\') ?? string.Empty;

        if (string.IsNullOrEmpty(baseFolder) && string.IsNullOrEmpty(child))
        {
            return $"{RcloneRemoteName}:";
        }
        if (string.IsNullOrEmpty(baseFolder))
        {
            return $"{RcloneRemoteName}:{child.Replace('\\', '/')}";
        }
        if (string.IsNullOrEmpty(child))
        {
            return $"{RcloneRemoteName}:{baseFolder.Replace('\\', '/')}";
        }
        return $"{RcloneRemoteName}:{baseFolder.Replace('\\', '/')}/{child.Replace('\\', '/')}";
    }
}
