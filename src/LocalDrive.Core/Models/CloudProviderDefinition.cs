namespace LocalDrive.Core.Models;

public enum CloudProviderType
{
    GoogleDrive,
    OneDrivePersonal,
    OneDriveBusiness,
    Dropbox,
    Box,
    S3Compatible,
    WebDav,
    Mega,
    PCloud,
    Ftp,
    Sftp,
    CustomRclone
}

public sealed record ProviderOptionField(
    string Key,
    string Label,
    string Placeholder,
    bool IsSecret = false,
    bool IsRequired = false,
    string? DefaultValue = null);

public sealed record CloudProviderDefinition(
    CloudProviderType ProviderType,
    string DisplayName,
    string ShortBadge,
    string RcloneBackendType,
    string Description,
    bool UsesBrowserOAuth,
    bool SupportsCustomOAuthClient,
    bool SupportsQuotaAbout,
    IReadOnlyDictionary<string, string> DefaultRcloneParameters,
    IReadOnlyList<ProviderOptionField> AdditionalFields);
