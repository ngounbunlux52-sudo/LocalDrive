using System.Net;
using System.Net.Http;
using System.Text.Json;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Accounts;
using LocalDrive.Infrastructure.Backups;
using LocalDrive.Infrastructure.Caching;
using LocalDrive.Infrastructure.Dependencies;
using LocalDrive.Infrastructure.Files;
using LocalDrive.Infrastructure.Logging;
using LocalDrive.Infrastructure.Mounting;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Providers;
using LocalDrive.Infrastructure.Rclone;
using LocalDrive.Infrastructure.Security;
using LocalDrive.Infrastructure.Transfers;
using Xunit;

namespace LocalDrive.Tests.Integration;

public sealed class RealWindowsFilesystemAndEngineTests : IAsyncLifetime
{
    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly WindowsCredentialStore _secretStore;
    private readonly LocalDriveDatabase _database;
    private readonly SettingsService _settingsService;
    private readonly ActivityLogger _logger;
    private readonly DependencyManager _dependencyManager;
    private readonly RcloneClient _rcloneClient;
    private readonly RcloneRcClient _rcClient;
    private readonly AccountService _accountService;
    private readonly MountManager _mountManager;
    private readonly CacheManager _cacheManager;
    private readonly TransferManager _transferManager;
    private readonly FileManagerService _fileManager;
    private readonly BackupService _backupService;

    public RealWindowsFilesystemAndEngineTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ld_int_test_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _secretStore = new WindowsCredentialStore(_paths, $"LocalDriveInt_{Guid.NewGuid():N}/");
        _database = new LocalDriveDatabase(_paths);
        _settingsService = new SettingsService(_paths);
        _logger = new ActivityLogger(_database);
        _dependencyManager = new DependencyManager(_paths, _settingsService, _logger);
        _rcloneClient = new RcloneClient(_paths, _secretStore, _dependencyManager, _logger);
        _rcClient = new RcloneRcClient();
        _accountService = new AccountService(_database, _rcloneClient, _secretStore, _logger);
        _mountManager = new MountManager(_database, _rcloneClient, _rcClient, _accountService, _dependencyManager, _settingsService, _logger);
        _cacheManager = new CacheManager(_paths, _database, _settingsService, _mountManager, _rcloneClient, _logger);
        _transferManager = new TransferManager(_database, _rcloneClient, _settingsService, _logger);
        _fileManager = new FileManagerService(_paths, _rcloneClient, _transferManager, _cacheManager, _settingsService, _logger);
        _backupService = new BackupService(_database, _accountService, _rcloneClient, _settingsService, _logger);
    }

    public async Task InitializeAsync()
    {
        var settings = await _settingsService.LoadAsync();
        settings.CustomRcloneExecutablePath = LocateWorkspaceRclone();
        await _settingsService.SaveAsync(settings);
    }

    public async Task DisposeAsync()
    {
        await _backupService.DisposeAsync();
        await _transferManager.DisposeAsync();
        await _mountManager.DisposeAsync();
        _secretStore.DeleteSecret(RcloneClient.ConfigPasswordSecretKey);

        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            await Task.Delay(250);
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore transient WinFsp/SQLite file release delay
        }
    }

    [Fact]
    public async Task ProviderSchemaContract_MatchesOfficialRcloneGoogleDriveAndOneDriveBackends()
    {
        var rcloneExe = _rcloneClient.ResolveExecutablePath();
        var res = await SafeProcessRunner.RunAsync(rcloneExe, new[] { "config", "providers" });
        Assert.True(res.IsSuccess);

        using var doc = JsonDocument.Parse(res.StandardOutput);
        var backendNames = doc.RootElement
            .EnumerateArray()
            .Select(e => e.GetProperty("Name").GetString())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach (var def in CloudProviderCatalog.GetAll().Where(d => d.ProviderType != CloudProviderType.CustomRclone))
        {
            Assert.Contains(def.RcloneBackendType, backendNames);
        }

        // Verify Google Drive ("drive") and Microsoft OneDrive ("onedrive") options exist in Rclone v1.76+
        var driveBackend = doc.RootElement.EnumerateArray().First(e => e.GetProperty("Name").GetString() == "drive");
        var driveOpts = driveBackend.GetProperty("Options").EnumerateArray().Select(o => o.GetProperty("Name").GetString()).ToHashSet();
        Assert.Contains("scope", driveOpts);
        Assert.Contains("client_id", driveOpts);
        Assert.Contains("client_secret", driveOpts);
        Assert.Contains("root_folder_id", driveOpts);
        Assert.Contains("team_drive", driveOpts);

        var oneDriveBackend = doc.RootElement.EnumerateArray().First(e => e.GetProperty("Name").GetString() == "onedrive");
        var oneDriveOpts = oneDriveBackend.GetProperty("Options").EnumerateArray().Select(o => o.GetProperty("Name").GetString()).ToHashSet();
        Assert.Contains("client_id", oneDriveOpts);
        Assert.Contains("client_secret", oneDriveOpts);
        Assert.Contains("region", oneDriveOpts);
        Assert.Contains("drive_id", oneDriveOpts);
        Assert.Contains("drive_type", oneDriveOpts);
    }

    [Fact]
    public async Task SimultaneousMultiAccountRealWinFspMount_ReadOnlyGuard_OnDemandReadWrite_AndLocalhostRcSecurity()
    {
        var deps = await _dependencyManager.CheckDependenciesAsync();
        Assert.True(deps.IsRcloneInstalled, "Rclone must be detected.");
        Assert.True(deps.IsWinFspInstalled, "WinFsp must be installed on this Windows host.");

        // Prepare two separate simulated cloud backends representing two connected accounts
        var cloudOrigin1 = Path.Combine(_tempRoot, "cloud_account_1_readonly");
        var cloudOrigin2 = Path.Combine(_tempRoot, "cloud_account_2_writable");
        Directory.CreateDirectory(cloudOrigin1);
        Directory.CreateDirectory(cloudOrigin2);

        await File.WriteAllTextAsync(Path.Combine(cloudOrigin1, "readonly_doc.txt"), "Account 1 Cloud Streamed Content");
        await File.WriteAllTextAsync(Path.Combine(cloudOrigin1, "unaccessed_large_blob.bin"), new string('Z', 128 * 1024));
        await File.WriteAllTextAsync(Path.Combine(cloudOrigin2, "hello_cloud2.txt"), "Account 2 Initial File");

        var acc1 = await _accountService.ConnectAccountAsync(
            CloudProviderType.CustomRclone,
            "Cloud Account 1 (Read-Only)",
            defaultRootFolder: string.Empty,
            createDedicatedTestFolder: false,
            customClientId: null,
            customClientSecret: null,
            extraOptions: new Dictionary<string, string>
            {
                ["rclone_backend_type"] = "alias",
                ["use_oauth_browser"] = "false",
                ["extra_key_values"] = $"remote={cloudOrigin1}"
            });

        var acc2 = await _accountService.ConnectAccountAsync(
            CloudProviderType.CustomRclone,
            "Cloud Account 2 (Writable)",
            defaultRootFolder: string.Empty,
            createDedicatedTestFolder: false,
            customClientId: null,
            customClientSecret: null,
            extraOptions: new Dictionary<string, string>
            {
                ["rclone_backend_type"] = "alias",
                ["use_oauth_browser"] = "false",
                ["extra_key_values"] = $"remote={cloudOrigin2}"
            });

        var freeLetters = DriveLetterValidator.GetAvailableDriveLetters();
        Assert.True(freeLetters.Count >= 2, "At least two unused Windows drive letters are required.");

        char letter1 = freeLetters[^2];
        char letter2 = freeLetters[^1];

        var cfg1 = await _mountManager.GetOrCreateConfigurationAsync(acc1);
        cfg1.DriveLetter = letter1;
        cfg1.VolumeName = "LD ReadOnly Test";
        cfg1.IsReadOnly = true;
        await _mountManager.SaveConfigurationAsync(cfg1);

        var cfg2 = await _mountManager.GetOrCreateConfigurationAsync(acc2);
        cfg2.DriveLetter = letter2;
        cfg2.VolumeName = "LD Writable Test";
        cfg2.IsReadOnly = false;
        cfg2.HasUserConfirmedWriteAccess = true;
        await _mountManager.SaveConfigurationAsync(cfg2);

        // Mount BOTH accounts simultaneously on distinct Windows drive letters via Rclone + WinFsp!
        var state1 = await _mountManager.MountAsync(acc1.Id);
        var state2 = await _mountManager.MountAsync(acc2.Id);

        Assert.Equal(MountStatus.Mounted, state1.Status);
        Assert.Equal(MountStatus.Mounted, state2.Status);
        Assert.True(Directory.Exists($"{letter1}:\\"));
        Assert.True(Directory.Exists($"{letter2}:\\"));

        // Verify both appear in Windows DriveInfo
        var winDrives = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        Assert.Contains(letter1, winDrives);
        Assert.Contains(letter2, winDrives);

        // Verify Localhost RC API blocks unauthenticated requests (Security requirement: authenticated localhost only)
        using (var rawHttp = new HttpClient())
        {
            var unauthResp = await rawHttp.PostAsync($"http://127.0.0.1:{state1.RcPort}/vfs/stats", new StringContent("{}"));
            Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);
        }

        // Verify on-demand read on Drive 1 (only accessed file enters VFS cache, unaccessed_large_blob.bin is NOT downloaded to cache!)
        var readText = await File.ReadAllTextAsync($"{letter1}:\\readonly_doc.txt");
        Assert.Equal("Account 1 Cloud Streamed Content", readText);

        var acc1CacheFiles = Directory.Exists(_settingsService.Current.GlobalCacheDirectory)
            ? Directory.GetFiles(_settingsService.Current.GlobalCacheDirectory, "*", SearchOption.AllDirectories)
            : Array.Empty<string>();
        Assert.DoesNotContain(acc1CacheFiles, f => f.EndsWith("unaccessed_large_blob.bin", StringComparison.OrdinalIgnoreCase));

        // Verify Read-Only protection blocks writing on Drive 1
        await Assert.ThrowsAnyAsync<IOException>(async () =>
        {
            await File.WriteAllTextAsync($"{letter1}:\\forbidden_write.txt", "Should fail on read-only mount");
        });

        // Verify folder creation & file upload through Windows filesystem on Writable Drive 2
        var newSubDir = $"{letter2}:\\Projects2026";
        Directory.CreateDirectory(newSubDir);
        var uploadedViaDrivePath = Path.Combine(newSubDir, "created_in_explorer.txt");
        await File.WriteAllTextAsync(uploadedViaDrivePath, "Uploaded seamlessly through WinFsp virtual drive!");

        // Unmount Drive 2 cleanly with pending-upload flush enabled and verify remote origin received the file!
        await _mountManager.UnmountAsync(acc2.Id, flushPendingUploadsFirst: true, forceIfOpenFiles: true);
        await _mountManager.UnmountAsync(acc1.Id, flushPendingUploadsFirst: true, forceIfOpenFiles: true);

        Assert.False(Directory.Exists($"{letter1}:\\"));
        Assert.False(Directory.Exists($"{letter2}:\\"));

        var remoteUploadedFile = Path.Combine(cloudOrigin2, "Projects2026", "created_in_explorer.txt");
        Assert.True(File.Exists(remoteUploadedFile), "File written to WinFsp virtual drive must be flushed and verified in remote cloud storage.");
        Assert.Equal("Uploaded seamlessly through WinFsp virtual drive!", await File.ReadAllTextAsync(remoteUploadedFile));
    }

    [Fact]
    public async Task CacheManager_NeverDeletesDirtyPendingUploadFilesDuringManualOrTargetCleanup()
    {
        var cacheRoot = _settingsService.Current.GlobalCacheDirectory;
        var vfsDataDir = Path.Combine(cacheRoot, "acct_test", "vfs", "drive", "Docs");
        var vfsMetaDir = Path.Combine(cacheRoot, "acct_test", "vfsMeta", "drive", "Docs");
        Directory.CreateDirectory(vfsDataDir);
        Directory.CreateDirectory(vfsMetaDir);

        var cleanData = Path.Combine(vfsDataDir, "clean_cached_video.mp4");
        var cleanMeta = Path.Combine(vfsMetaDir, "clean_cached_video.mp4");
        await File.WriteAllBytesAsync(cleanData, new byte[64 * 1024]);
        await File.WriteAllTextAsync(cleanMeta, """{"Dirty": false, "Size": 65536}""");

        var dirtyData = Path.Combine(vfsDataDir, "pending_upload_contract.docx");
        var dirtyMeta = Path.Combine(vfsMetaDir, "pending_upload_contract.docx");
        await File.WriteAllBytesAsync(dirtyData, new byte[32 * 1024]);
        await File.WriteAllTextAsync(dirtyMeta, """{"Dirty": true, "Size": 32768}""");

        var beforeStats = await _cacheManager.InspectCacheAsync();
        Assert.Equal(2, beforeStats.TotalCachedFiles);
        Assert.Equal(1, beforeStats.DirtyPendingUploadFiles);
        Assert.Equal(64 * 1024, beforeStats.EvictableCleanBytes);
        Assert.Equal(32 * 1024, beforeStats.ProtectedDirtyUploadBytes);

        var cleanup = await _cacheManager.CleanupEligibleCacheAsync(targetBytesToKeep: 0);

        Assert.Equal(1, cleanup.DeletedFilesCount);
        Assert.Equal(1, cleanup.SkippedDirtyOrLockedCount);
        Assert.False(File.Exists(cleanData), "Clean cached file should be evicted.");
        Assert.True(File.Exists(dirtyData), "Dirty cached file with pending upload MUST NEVER be deleted.");
        Assert.True(File.Exists(dirtyMeta), "Dirty vfsMeta sidecar MUST NEVER be deleted.");
    }

    [Fact]
    public async Task TransferManager_CrashRecovery_VerifiedCrossAccountMove_BackupRestore_AndSafeDisconnect()
    {
        var originA = Path.Combine(_tempRoot, "account_a_cloud");
        var originB = Path.Combine(_tempRoot, "account_b_cloud");
        var localBackupSrc = Path.Combine(_tempRoot, "local_work_folder");
        var localRestoreDst = Path.Combine(_tempRoot, "local_restored_folder");
        Directory.CreateDirectory(originA);
        Directory.CreateDirectory(originB);
        Directory.CreateDirectory(localBackupSrc);

        await File.WriteAllTextAsync(Path.Combine(originA, "move_me_safely.txt"), "Important Cross-Account Payload 2026");
        await File.WriteAllTextAsync(Path.Combine(localBackupSrc, "financials.csv"), "id,amount\n1,5000\n2,9200");

        var accA = await _accountService.ConnectAccountAsync(
            CloudProviderType.CustomRclone, "Account A", "", false, null, null,
            new Dictionary<string, string>
            {
                ["rclone_backend_type"] = "alias",
                ["use_oauth_browser"] = "false",
                ["extra_key_values"] = $"remote={originA}"
            });

        var accB = await _accountService.ConnectAccountAsync(
            CloudProviderType.CustomRclone, "Account B", "", false, null, null,
            new Dictionary<string, string>
            {
                ["rclone_backend_type"] = "alias",
                ["use_oauth_browser"] = "false",
                ["extra_key_values"] = $"remote={originB}"
            });

        // 1. Simulate a crashed InProgress job in SQLite and verify InitializeAndRecoverIncompleteJobsAsync recovers & completes it
        var crashSimulatedSource = Path.Combine(localBackupSrc, "financials.csv");
        var crashedJob = new TransferJob
        {
            FileName = "financials.csv",
            SourceDisplay = crashSimulatedSource,
            DestinationDisplay = "Account A: /recovered.csv",
            SourceRcloneSpec = crashSimulatedSource,
            DestinationRcloneSpec = accA.BuildRemotePath("recovered.csv"),
            Direction = TransferDirection.Upload,
            TotalBytes = new FileInfo(crashSimulatedSource).Length,
            Status = TransferStatus.InProgress
        };
        await _database.UpsertTransferJobAsync(crashedJob);
        await _transferManager.InitializeAndRecoverIncompleteJobsAsync();

        await WaitForTransferCompletionAsync(crashedJob.Id);
        Assert.True(File.Exists(Path.Combine(originA, "recovered.csv")));

        // 2. Verified Cross-Account Move (Account A -> Account B): copies, verifies integrity, then removes from A
        var itemsA = await _fileManager.BrowseAsync(accA, "");
        var fileToMove = itemsA.First(i => i.Name == "move_me_safely.txt");
        var moveJob = await _fileManager.EnqueueCopyOrMoveBetweenAccountsAsync(accA, fileToMove, accB, "Imported", moveAfterVerification: true, CancellationToken.None);

        await WaitForTransferCompletionAsync(moveJob.Id);
        Assert.True(File.Exists(Path.Combine(originB, "Imported", "move_me_safely.txt")));
        Assert.False(File.Exists(Path.Combine(originA, "move_me_safely.txt")));

        // 3. Non-destructive Backup & Restore with post-copy integrity verification
        var backupJob = await _backupService.SaveBackupJobAsync(new BackupJob
        {
            Name = "Work CSV Backup",
            Direction = BackupDirection.LocalToCloud,
            AccountId = accB.Id,
            LocalFolderPath = localBackupSrc,
            CloudFolderPath = "Backups/Work",
            Schedule = BackupScheduleKind.ManualOnly,
            VerifyIntegrityAfterCopy = true
        });

        await _backupService.RunBackupNowAsync(backupJob.Id);
        Assert.True(File.Exists(Path.Combine(originB, "Backups", "Work", "financials.csv")));

        await _backupService.RestoreBackupAsync(backupJob.Id, localRestoreDst);
        Assert.True(File.Exists(Path.Combine(localRestoreDst, "financials.csv")));

        // 4. Disconnecting Account B must NEVER delete remote cloud files!
        await _accountService.DisconnectAccountAsync(accB.Id);
        Assert.True(File.Exists(Path.Combine(originB, "Imported", "move_me_safely.txt")));
        Assert.True(File.Exists(Path.Combine(originB, "Backups", "Work", "financials.csv")));
    }

    private async Task WaitForTransferCompletionAsync(string jobId)
    {
        for (int i = 0; i < 60; i++)
        {
            var job = _transferManager.GetActiveAndRecentJobs().FirstOrDefault(j => j.Id == jobId);
            if (job?.Status == TransferStatus.Completed) return;
            if (job?.Status == TransferStatus.Failed)
            {
                throw new InvalidOperationException($"Transfer job failed unexpectedly: {job.ErrorMessage}");
            }
            await Task.Delay(250);
        }
        throw new TimeoutException($"Timed out waiting for transfer job {jobId} to complete.");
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
}
