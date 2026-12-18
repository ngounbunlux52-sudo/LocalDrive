using LocalDrive.Infrastructure.Dependencies;
using LocalDrive.Infrastructure.Logging;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Rclone;
using LocalDrive.Infrastructure.Security;
using Xunit;

namespace LocalDrive.Tests.Security;

public sealed class SecurityAndEncryptedVaultTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly WindowsCredentialStore _secretStore;

    public SecurityAndEncryptedVaultTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ld_sec_test_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _secretStore = new WindowsCredentialStore(_paths, $"LocalDriveTest_{Guid.NewGuid():N}/");
    }

    [Fact]
    public void WindowsCredentialStore_ProtectsSmallAndLargeOAuthSecretsViaDpapi()
    {
        const string smallKey = "SmallApiToken";
        const string smallValue = "secret-oauth-value-12345";
        _secretStore.SaveSecret(smallKey, smallValue);

        Assert.True(_secretStore.HasSecret(smallKey));
        Assert.Equal(smallValue, _secretStore.GetSecret(smallKey));

        // Verify vault file on disk does NOT contain plaintext
        var vaultFiles = Directory.GetFiles(_paths.VaultDirectory, "*.dpapi");
        Assert.NotEmpty(vaultFiles);
        foreach (var file in vaultFiles)
        {
            var rawText = File.ReadAllText(file);
            Assert.DoesNotContain(smallValue, rawText);
        }

        // Test >3 KB OAuth JSON payload exceeding Win32 CRED_MAX_CREDENTIAL_BLOB_SIZE (2560 bytes)
        var largeKey = "LargeMicrosoftGraphOAuthToken";
        var largeToken = "{\"access_token\":\"" + new string('X', 3400) + "\",\"refresh_token\":\"" + new string('Y', 1200) + "\"}";
        _secretStore.SaveSecret(largeKey, largeToken);
        Assert.Equal(largeToken, _secretStore.GetSecret(largeKey));

        _secretStore.DeleteSecret(smallKey);
        _secretStore.DeleteSecret(largeKey);
        Assert.False(_secretStore.HasSecret(smallKey));
        Assert.Null(_secretStore.GetSecret(largeKey));
    }

    [Fact]
    public async Task RcloneClient_EncryptsConfigOnDiskWithZeroPlaintextLeakage()
    {
        var repoRclone = LocateWorkspaceRclone();
        var db = new LocalDriveDatabase(_paths);
        var settingsSvc = new SettingsService(_paths);
        var settings = await settingsSvc.LoadAsync();
        settings.CustomRcloneExecutablePath = repoRclone;
        await settingsSvc.SaveAsync(settings);

        var logger = new ActivityLogger(db);
        var depMgr = new DependencyManager(_paths, settingsSvc, logger);
        var rclone = new RcloneClient(_paths, _secretStore, depMgr, logger);

        await rclone.EnsureEncryptedConfigInitializedAsync();
        var secretFolder = Path.Combine(_tempRoot, "super_sensitive_cloud_target");
        Directory.CreateDirectory(secretFolder);

        await rclone.CreateOrUpdateRemoteAsync(
            "ld_secret_remote",
            "alias",
            new Dictionary<string, string> { ["remote"] = secretFolder },
            triggerInteractiveOAuth: false);

        var rawConfigOnDisk = await File.ReadAllTextAsync(_paths.RcloneConfigPath);
        Assert.Contains("RCLONE_ENCRYPT_V0:", rawConfigOnDisk);
        Assert.DoesNotContain("ld_secret_remote", rawConfigOnDisk);
        Assert.DoesNotContain("super_sensitive_cloud_target", rawConfigOnDisk);

        var remotes = await rclone.ListConfiguredRemotesAsync();
        Assert.Contains("ld_secret_remote", remotes);
    }

    private static string LocateWorkspaceRclone()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, ".tools", "rclone", "rclone.exe");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Test requires .tools/rclone/rclone.exe");
    }

    public void Dispose()
    {
        _secretStore.DeleteSecret(RcloneClient.ConfigPasswordSecretKey);
        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup locks
        }
    }
}
