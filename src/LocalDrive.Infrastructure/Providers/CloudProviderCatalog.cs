using LocalDrive.Core.Models;

namespace LocalDrive.Infrastructure.Providers;

public static class CloudProviderCatalog
{
    private static readonly IReadOnlyList<CloudProviderDefinition> Definitions = new List<CloudProviderDefinition>
    {
        new(
            CloudProviderType.GoogleDrive,
            "Google Drive",
            "GDrive",
            "drive",
            "Connect Personal Google Drive or Google Workspace accounts via official browser OAuth 2.0.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>
            {
                ["scope"] = "drive"
            },
            AdditionalFields: new List<ProviderOptionField>
            {
                new("root_folder_id", "Specific Folder ID (Optional)", "Leave blank for My Drive root"),
                new("team_drive", "Shared Drive ID (Optional)", "Leave blank unless mounting a Shared/Team Drive")
            }),

        new(
            CloudProviderType.OneDrivePersonal,
            "Microsoft OneDrive Personal",
            "OneDrive",
            "onedrive",
            "Connect personal Microsoft OneDrive storage via secure Microsoft browser OAuth 2.0.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>
            {
                ["region"] = "global"
            },
            AdditionalFields: Array.Empty<ProviderOptionField>()),

        new(
            CloudProviderType.OneDriveBusiness,
            "Microsoft OneDrive Business",
            "OneDrive Biz",
            "onedrive",
            "Connect Microsoft 365 Work, School, or SharePoint OneDrive for Business via browser OAuth 2.0.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>
            {
                ["region"] = "global"
            },
            AdditionalFields: new List<ProviderOptionField>
            {
                new("region", "Microsoft Cloud Region (Optional)", "global, us, de, or cn", DefaultValue: "global")
            }),

        new(
            CloudProviderType.Dropbox,
            "Dropbox",
            "Dropbox",
            "dropbox",
            "Connect Dropbox Personal or Business storage via official Dropbox browser OAuth 2.0.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>(),
            AdditionalFields: Array.Empty<ProviderOptionField>()),

        new(
            CloudProviderType.Box,
            "Box",
            "Box",
            "box",
            "Connect Box cloud content storage via official Box browser OAuth 2.0.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>(),
            AdditionalFields: Array.Empty<ProviderOptionField>()),

        new(
            CloudProviderType.PCloud,
            "pCloud",
            "pCloud",
            "pcloud",
            "Connect pCloud storage via official browser OAuth 2.0.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>(),
            AdditionalFields: Array.Empty<ProviderOptionField>()),

        new(
            CloudProviderType.S3Compatible,
            "S3 Compatible (AWS / Cloudflare R2 / Backblaze B2 / Wasabi)",
            "S3",
            "s3",
            "Connect Amazon S3 or any S3-compatible object storage bucket using scoped access keys.",
            UsesBrowserOAuth: false,
            SupportsCustomOAuthClient: false,
            SupportsQuotaAbout: false,
            DefaultRcloneParameters: new Dictionary<string, string>
            {
                ["provider"] = "Other",
                ["env_auth"] = "false"
            },
            AdditionalFields: new List<ProviderOptionField>
            {
                new("provider", "S3 Provider", "AWS, Cloudflare, Wasabi, DigitalOcean, Minio, or Other", IsRequired: true, DefaultValue: "AWS"),
                new("access_key_id", "Access Key ID", "Scoped S3 Access Key ID", IsRequired: true),
                new("secret_access_key", "Secret Access Key", "Scoped S3 Secret Key", IsSecret: true, IsRequired: true),
                new("region", "Region", "e.g. us-east-1 or auto", DefaultValue: "us-east-1"),
                new("endpoint", "Custom Endpoint URL (Optional)", "e.g. https://<account>.r2.cloudflarestorage.com")
            }),

        new(
            CloudProviderType.WebDav,
            "Nextcloud / OwnCloud / WebDAV",
            "WebDAV",
            "webdav",
            "Connect Nextcloud, OwnCloud, SharePoint DAV, or any HTTPS WebDAV server using an app token.",
            UsesBrowserOAuth: false,
            SupportsCustomOAuthClient: false,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>
            {
                ["vendor"] = "other"
            },
            AdditionalFields: new List<ProviderOptionField>
            {
                new("url", "WebDAV Server URL", "https://cloud.example.com/remote.php/dav/files/user/", IsRequired: true),
                new("vendor", "Server Type", "nextcloud, owncloud, sharepoint, or other", DefaultValue: "nextcloud"),
                new("user", "Username", "Account username", IsRequired: true),
                new("pass", "App Password / Token", "Scoped application password", IsSecret: true, IsRequired: true)
            }),

        new(
            CloudProviderType.Ftp,
            "FTP / FTPS Storage Server",
            "FTP",
            "ftp",
            "Connect an FTP or encrypted FTPS (Explicit TLS) server directly as a virtual Windows drive.",
            UsesBrowserOAuth: false,
            SupportsCustomOAuthClient: false,
            SupportsQuotaAbout: false,
            DefaultRcloneParameters: new Dictionary<string, string>(),
            AdditionalFields: new List<ProviderOptionField>
            {
                new("host", "FTP Hostname or IP", "ftp.example.com", IsRequired: true),
                new("port", "FTP Port", "21", DefaultValue: "21"),
                new("user", "Username", "ftpuser", IsRequired: true),
                new("pass", "Password", "FTP account password", IsSecret: true, IsRequired: true),
                new("explicit_tls", "Use Explicit TLS / FTPS (true/false)", "true or false", DefaultValue: "false")
            }),

        new(
            CloudProviderType.Sftp,
            "SFTP / SSH Storage Server",
            "SFTP",
            "sftp",
            "Mount a remote Linux/NAS server over encrypted SSH File Transfer Protocol.",
            UsesBrowserOAuth: false,
            SupportsCustomOAuthClient: false,
            SupportsQuotaAbout: false,
            DefaultRcloneParameters: new Dictionary<string, string>(),
            AdditionalFields: new List<ProviderOptionField>
            {
                new("host", "SSH Hostname or IP", "nas.example.com", IsRequired: true),
                new("port", "SSH Port", "22", DefaultValue: "22"),
                new("user", "SSH Username", "ubuntu", IsRequired: true),
                new("key_file", "Private Key Path (Optional)", @"C:\Users\You\.ssh\id_ed25519"),
                new("pass", "SSH Password (Optional if using key)", "Leave empty when using SSH key", IsSecret: true)
            }),

        new(
            CloudProviderType.CustomRclone,
            "Extensible Rclone Provider",
            "Custom",
            "custom",
            "Connect any of Rclone's 70+ cloud storage backends by specifying its Rclone backend type and options.",
            UsesBrowserOAuth: true,
            SupportsCustomOAuthClient: true,
            SupportsQuotaAbout: true,
            DefaultRcloneParameters: new Dictionary<string, string>(),
            AdditionalFields: new List<ProviderOptionField>
            {
                new("rclone_backend_type", "Rclone Backend Type", "e.g. b2, mega, protondrive, azureblob, gcs, ftp", IsRequired: true),
                new("use_oauth_browser", "Use Browser OAuth (true/false)", "true or false", DefaultValue: "true"),
                new("extra_key_values", "Additional Options (key=value per line)", "key1=value1")
            })
    };

    public static IReadOnlyList<CloudProviderDefinition> GetAll() => Definitions;

    public static CloudProviderDefinition GetByType(CloudProviderType type) =>
        Definitions.FirstOrDefault(d => d.ProviderType == type) ?? Definitions[0];
}
