namespace LocalDrive.Infrastructure.Persistence;

public sealed class AppPaths
{
    public string DataRoot { get; }
    public string DatabasePath { get; }
    public string SettingsFilePath { get; }
    public string SecurityDirectory { get; }
    public string VaultDirectory { get; }
    public string RcloneConfigPath { get; }
    public string ManagedBinDirectory { get; }
    public string DefaultCacheDirectory { get; }
    public string OfflinePinnedDirectory { get; }
    public string UpdatesStagingDirectory { get; }
    public string RecoverySnapshotDirectory { get; }

    public AppPaths(string? customRootDirectory = null)
    {
        DataRoot = string.IsNullOrWhiteSpace(customRootDirectory)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LocalDrive")
            : Path.GetFullPath(customRootDirectory);

        DatabasePath = Path.Combine(DataRoot, "localdrive.db");
        SettingsFilePath = Path.Combine(DataRoot, "settings.json");
        SecurityDirectory = Path.Combine(DataRoot, "security");
        VaultDirectory = Path.Combine(SecurityDirectory, "vault");
        RcloneConfigPath = Path.Combine(SecurityDirectory, "rclone.conf");
        ManagedBinDirectory = Path.Combine(DataRoot, "bin");
        DefaultCacheDirectory = Path.Combine(DataRoot, "cache", "vfs_root");
        OfflinePinnedDirectory = Path.Combine(DataRoot, "offline_copies");
        UpdatesStagingDirectory = Path.Combine(DataRoot, "updates");
        RecoverySnapshotDirectory = Path.Combine(DataRoot, "recovery_snapshots");

        EnsureDirectoriesExist();
    }

    public void EnsureDirectoriesExist()
    {
        Directory.CreateDirectory(DataRoot);
        Directory.CreateDirectory(SecurityDirectory);
        Directory.CreateDirectory(VaultDirectory);
        Directory.CreateDirectory(ManagedBinDirectory);
        Directory.CreateDirectory(DefaultCacheDirectory);
        Directory.CreateDirectory(OfflinePinnedDirectory);
        Directory.CreateDirectory(UpdatesStagingDirectory);
        Directory.CreateDirectory(RecoverySnapshotDirectory);
    }
}
