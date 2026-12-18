using System.Text.Json;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Caching;

public sealed class CacheManager : ICacheManager
{
    private readonly AppPaths _paths;
    private readonly LocalDriveDatabase _database;
    private readonly ISettingsService _settingsService;
    private readonly IMountManager _mountManager;
    private readonly IRcloneClient _rcloneClient;
    private readonly IActivityLogger _logger;

    public CacheManager(
        AppPaths paths,
        LocalDriveDatabase database,
        ISettingsService settingsService,
        IMountManager mountManager,
        IRcloneClient rcloneClient,
        IActivityLogger logger)
    {
        _paths = paths;
        _database = database;
        _settingsService = settingsService;
        _mountManager = mountManager;
        _rcloneClient = rcloneClient;
        _logger = logger;
    }

    public IReadOnlyList<PhysicalDiskSummary> GetAvailablePhysicalDisks(IEnumerable<char>? activeVirtualDrives = null)
    {
        var virtualLetters = (activeVirtualDrives ?? _mountManager.GetActiveStates().Select(s => s.DriveLetter))
            .Select(char.ToUpperInvariant)
            .ToHashSet();

        var disks = new List<PhysicalDiskSummary>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (!drive.IsReady) continue;
                if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable)) continue;
                var letter = char.ToUpperInvariant(drive.Name[0]);
                if (virtualLetters.Contains(letter)) continue;
                if (string.Equals(drive.DriveFormat, "rclone", StringComparison.OrdinalIgnoreCase) ||
                    drive.DriveFormat.Contains("FUSE", StringComparison.OrdinalIgnoreCase) ||
                    drive.DriveFormat.Contains("WinFsp", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                disks.Add(new PhysicalDiskSummary(
                    drive.RootDirectory.FullName,
                    drive.VolumeLabel,
                    drive.DriveFormat,
                    drive.TotalSize,
                    drive.AvailableFreeSpace));
            }
            catch
            {
                // Skip inaccessible drives
            }
        }
        return disks;
    }

    public async Task<CacheStatistics> InspectCacheAsync(CancellationToken ct = default)
    {
        var settings = _settingsService.Current;
        var cacheRoot = string.IsNullOrWhiteSpace(settings.GlobalCacheDirectory)
            ? _paths.DefaultCacheDirectory
            : settings.GlobalCacheDirectory;

        Directory.CreateDirectory(cacheRoot);

        var rootDrive = Path.GetPathRoot(cacheRoot) ?? "C:\\";
        long physTotal = 0;
        long physFree = 0;
        try
        {
            var di = new DriveInfo(rootDrive);
            if (di.IsReady)
            {
                physTotal = di.TotalSize;
                physFree = di.AvailableFreeSpace;
            }
        }
        catch
        {
            // Fallback to 0 if drive unreachable
        }

        var pendingQueue = await _mountManager.GetAllPendingUploadsAsync(ct);
        var pendingNames = pendingQueue
            .Select(p => p.RelativeName.Replace('\\', '/').Trim('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var entries = await Task.Run(() => ScanCacheEntries(cacheRoot, pendingNames), ct);

        long totalCacheBytes = 0;
        long evictableBytes = 0;
        long dirtyProtectedBytes = 0;
        int dirtyCount = 0;

        foreach (var entry in entries)
        {
            totalCacheBytes += entry.DiskBytesUsed;
            if (entry.IsDirtyPendingUpload || entry.IsLockedByOpenHandle)
            {
                dirtyProtectedBytes += entry.DiskBytesUsed;
                if (entry.IsDirtyPendingUpload) dirtyCount++;
            }
            else
            {
                evictableBytes += entry.DiskBytesUsed;
            }
        }

        // Also include live RC-reported pending uploads count if higher
        dirtyCount = Math.Max(dirtyCount, pendingQueue.Count);

        var offlinePins = await _database.LoadOfflinePinsAsync(null, ct);
        long offlineBytes = 0;
        foreach (var pin in offlinePins)
        {
            if (File.Exists(pin.LocalOfflineFilePath))
            {
                offlineBytes += new FileInfo(pin.LocalOfflineFilePath).Length;
            }
        }

        const long criticalThreshold = 1536L * 1024 * 1024; // 1.5 GB
        bool isCritical = physTotal > 0 && physFree < criticalThreshold;
        bool isLowWarning = physTotal > 0 && (isCritical || physFree < settings.DefaultMinFreeSpaceBytes);

        string? alert = null;
        if (isCritical)
        {
            alert = $"CRITICAL: Only {ByteFormatter.FormatBytes(physFree)} free on physical disk {rootDrive}. Run Safe Cache Cleanup or relocate cache immediately.";
        }
        else if (isLowWarning)
        {
            alert = $"Low disk space notice: {ByteFormatter.FormatBytes(physFree)} remaining on {rootDrive} (below {ByteFormatter.FormatBytes(settings.DefaultMinFreeSpaceBytes)} protection threshold).";
        }

        return new CacheStatistics
        {
            CacheRootDirectory = cacheRoot,
            PhysicalDriveRoot = rootDrive,
            PhysicalDriveTotalBytes = physTotal,
            PhysicalDriveFreeBytes = physFree,
            TargetCacheMaxBytes = settings.DefaultCacheSizeTargetBytes,
            MinFreeSpaceProtectionBytes = settings.DefaultMinFreeSpaceBytes,
            VfsCacheBytesOnDisk = totalCacheBytes,
            EvictableCleanBytes = evictableBytes,
            ProtectedDirtyUploadBytes = dirtyProtectedBytes,
            OfflinePinnedCopiesBytes = offlineBytes,
            TotalCachedFiles = entries.Count,
            DirtyPendingUploadFiles = dirtyCount,
            OfflinePinnedFilesCount = offlinePins.Count,
            IsLowDiskSpaceWarning = isLowWarning,
            IsCriticalDiskSpaceAlert = isCritical,
            AlertMessage = alert,
            SampledUtc = DateTimeOffset.UtcNow
        };
    }

    public async Task<CacheCleanupResult> CleanupEligibleCacheAsync(long? targetBytesToKeep = null, CancellationToken ct = default)
    {
        var settings = _settingsService.Current;
        var cacheRoot = string.IsNullOrWhiteSpace(settings.GlobalCacheDirectory)
            ? _paths.DefaultCacheDirectory
            : settings.GlobalCacheDirectory;

        if (!Directory.Exists(cacheRoot))
        {
            return new CacheCleanupResult(0, 0, 0, 0);
        }

        var pendingQueue = await _mountManager.GetAllPendingUploadsAsync(ct);
        var pendingNames = pendingQueue
            .Select(p => p.RelativeName.Replace('\\', '/').Trim('/'))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var result = await Task.Run(() =>
        {
            var entries = ScanCacheEntries(cacheRoot, pendingNames);
            long currentTotal = entries.Sum(e => e.DiskBytesUsed);
            long keepTarget = targetBytesToKeep ?? 0L;

            int deleted = 0;
            long freed = 0;
            int skippedProtected = 0;
            long protectedBytes = 0;

            // Evict oldest-accessed clean files first (LRU)
            foreach (var entry in entries.OrderBy(e => e.LastAccessedUtc))
            {
                ct.ThrowIfCancellationRequested();

                if (entry.IsDirtyPendingUpload || entry.IsLockedByOpenHandle)
                {
                    skippedProtected++;
                    protectedBytes += entry.DiskBytesUsed;
                    continue;
                }

                if (currentTotal <= keepTarget)
                {
                    continue;
                }

                // Double-check file isn't locked or dirty right before removal
                if (IsFileLocked(entry.FullDataPath) || IsMetaMarkedDirty(entry.FullMetaPath))
                {
                    skippedProtected++;
                    protectedBytes += entry.DiskBytesUsed;
                    continue;
                }

                try
                {
                    File.Delete(entry.FullDataPath);
                    if (!string.IsNullOrWhiteSpace(entry.FullMetaPath) && File.Exists(entry.FullMetaPath))
                    {
                        File.Delete(entry.FullMetaPath);
                    }
                    deleted++;
                    freed += entry.DiskBytesUsed;
                    currentTotal -= entry.DiskBytesUsed;
                }
                catch
                {
                    skippedProtected++;
                    protectedBytes += entry.DiskBytesUsed;
                }
            }

            return new CacheCleanupResult(deleted, freed, skippedProtected, protectedBytes);
        }, ct);

        _logger.Info(
            "Cache",
            $"Safe cache cleanup removed {result.DeletedFilesCount} clean cached file(s) ({ByteFormatter.FormatBytes(result.FreedBytes)} freed); protected {result.SkippedDirtyOrLockedCount} active/pending-upload file(s).");

        return result;
    }

    public async Task ChangeCacheDirectoryAsync(string newCacheDirectory, IEnumerable<char> activeVirtualDrives, CancellationToken ct = default)
    {
        var allMountedOrConfiguredLetters = activeVirtualDrives
            .Concat(_mountManager.GetActiveStates().Select(s => s.DriveLetter))
            .Distinct()
            .ToArray();

        var validation = CachePathValidator.Validate(newCacheDirectory, allMountedOrConfiguredLetters);
        if (!validation.IsValid || string.IsNullOrWhiteSpace(validation.NormalizedFullPath))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.InvalidCacheDirectory,
                "Invalid Cache Folder Location",
                validation.ErrorMessage ?? "The selected cache folder is not on an eligible physical disk.",
                "Select a folder on a local physical SSD or HDD (never inside a mounted virtual cloud drive).");
        }

        Directory.CreateDirectory(validation.NormalizedFullPath);
        var updated = _settingsService.Current;
        updated.GlobalCacheDirectory = validation.NormalizedFullPath;
        await _settingsService.SaveAsync(updated, ct);
        _logger.Success("Cache", $"Updated VFS streaming cache location to '{validation.NormalizedFullPath}'. Active mounts will use the new path on next mount.");
    }

    public Task<IReadOnlyList<OfflinePinnedItem>> GetOfflinePinnedItemsAsync(string? accountId = null, CancellationToken ct = default) =>
        _database.LoadOfflinePinsAsync(accountId, ct);

    public async Task<OfflinePinnedItem> PinFileOfflineAsync(
        CloudAccount account,
        CloudFileItem file,
        IProgress<RcloneProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        if (file.IsDirectory)
        {
            throw new InvalidOperationException("Select individual files to pin offline, or use Backup & Restore for full directory offline mirrors.");
        }

        var safeRel = file.RelativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
        var localDest = Path.Combine(_paths.OfflinePinnedDirectory, account.RcloneRemoteName, safeRel);
        Directory.CreateDirectory(Path.GetDirectoryName(localDest)!);

        var pin = new OfflinePinnedItem
        {
            AccountId = account.Id,
            AccountDisplayName = account.DisplayName,
            RemoteRelativePath = file.RelativePath,
            LocalOfflineFilePath = localDest,
            SizeBytes = file.SizeBytes,
            RemoteModifiedUtc = file.ModifiedUtc,
            Status = OfflineSyncStatus.Syncing
        };

        await _database.UpsertOfflinePinAsync(pin, ct);

        try
        {
            var settings = _settingsService.Current;
            await _rcloneClient.CopyWithProgressAsync(
                account.BuildRemotePath(file.RelativePath),
                localDest,
                isSingleFile: true,
                concurrency: 1,
                bandwidthLimitKbps: settings.GlobalBandwidthLimitKbps,
                tpsLimit: settings.ProviderTpsLimit,
                maxRetries: settings.MaxAutomaticRetries,
                progress: progress,
                ct: ct);

            pin.Status = OfflineSyncStatus.Synced;
            pin.SizeBytes = File.Exists(localDest) ? new FileInfo(localDest).Length : file.SizeBytes;
            pin.LastSyncedUtc = DateTimeOffset.UtcNow;
            pin.LastError = null;
            await _database.UpsertOfflinePinAsync(pin, ct);
            _logger.Success("Offline Copy", $"Pinned '{file.Name}' ({ByteFormatter.FormatBytes(pin.SizeBytes)}) for offline local access.");
            return pin;
        }
        catch (Exception ex)
        {
            pin.Status = OfflineSyncStatus.Failed;
            pin.LastError = ex.Message;
            await _database.UpsertOfflinePinAsync(pin, ct);
            _logger.Error("Offline Copy", $"Failed to pin '{file.Name}' offline", ex);
            throw;
        }
    }

    public async Task UnpinOfflineFileAsync(string pinnedItemId, bool deleteLocalOfflineCopy = true, CancellationToken ct = default)
    {
        var all = await _database.LoadOfflinePinsAsync(null, ct);
        var match = all.FirstOrDefault(p => string.Equals(p.Id, pinnedItemId, StringComparison.OrdinalIgnoreCase));
        if (match is null) return;

        if (deleteLocalOfflineCopy && File.Exists(match.LocalOfflineFilePath))
        {
            File.Delete(match.LocalOfflineFilePath);
        }

        await _database.DeleteOfflinePinAsync(pinnedItemId, ct);
        _logger.Info("Offline Copy", $"Removed offline local copy for '{match.RemoteRelativePath}' (cloud copy remains intact).");
    }

    public async Task RefreshOfflinePinnedItemsAsync(CancellationToken ct = default)
    {
        var accounts = (await _database.LoadAccountsAsync(ct)).ToDictionary(a => a.Id, StringComparer.OrdinalIgnoreCase);
        var pins = await _database.LoadOfflinePinsAsync(null, ct);
        var settings = _settingsService.Current;

        foreach (var pin in pins)
        {
            if (!accounts.TryGetValue(pin.AccountId, out var account)) continue;
            try
            {
                pin.Status = OfflineSyncStatus.Syncing;
                await _database.UpsertOfflinePinAsync(pin, ct);

                Directory.CreateDirectory(Path.GetDirectoryName(pin.LocalOfflineFilePath)!);
                await _rcloneClient.CopyWithProgressAsync(
                    account.BuildRemotePath(pin.RemoteRelativePath),
                    pin.LocalOfflineFilePath,
                    isSingleFile: true,
                    concurrency: 1,
                    bandwidthLimitKbps: settings.GlobalBandwidthLimitKbps,
                    tpsLimit: settings.ProviderTpsLimit,
                    maxRetries: settings.MaxAutomaticRetries,
                    progress: null,
                    ct: ct);

                pin.Status = OfflineSyncStatus.Synced;
                if (File.Exists(pin.LocalOfflineFilePath))
                {
                    pin.SizeBytes = new FileInfo(pin.LocalOfflineFilePath).Length;
                }
                pin.LastSyncedUtc = DateTimeOffset.UtcNow;
                pin.LastError = null;
                await _database.UpsertOfflinePinAsync(pin, ct);
            }
            catch (Exception ex)
            {
                pin.Status = OfflineSyncStatus.Failed;
                pin.LastError = ex.Message;
                await _database.UpsertOfflinePinAsync(pin, ct);
            }
        }
    }

    private static List<CachedFileEntry> ScanCacheEntries(string cacheRoot, HashSet<string> pendingUploadNames)
    {
        var results = new List<CachedFileEntry>();
        if (!Directory.Exists(cacheRoot))
        {
            return results;
        }

        // Scan per-account cache roots as well as direct vfs directories
        var vfsDirs = Directory.GetDirectories(cacheRoot, "vfs", SearchOption.AllDirectories);
        foreach (var vfsDir in vfsDirs)
        {
            var parentDir = Path.GetDirectoryName(vfsDir) ?? cacheRoot;
            var vfsMetaDir = Path.Combine(parentDir, "vfsMeta");

            foreach (var dataFile in Directory.EnumerateFiles(vfsDir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(dataFile);
                    var relFromVfs = Path.GetRelativePath(vfsDir, dataFile);
                    var candidateMeta = Path.Combine(vfsMetaDir, relFromVfs);
                    string? metaPath = File.Exists(candidateMeta) ? candidateMeta : null;

                    var normalizedRel = relFromVfs.Replace('\\', '/');
                    bool inQueue = pendingUploadNames.Any(q => normalizedRel.EndsWith(q, StringComparison.OrdinalIgnoreCase));
                    bool metaDirty = IsMetaMarkedDirty(metaPath);
                    bool locked = IsFileLocked(dataFile);

                    var lastAccess = fi.LastAccessTimeUtc > fi.LastWriteTimeUtc ? fi.LastAccessTimeUtc : fi.LastWriteTimeUtc;

                    results.Add(new CachedFileEntry(
                        FullDataPath: dataFile,
                        FullMetaPath: metaPath,
                        RelativePath: relFromVfs,
                        DiskBytesUsed: fi.Length,
                        LastAccessedUtc: new DateTimeOffset(lastAccess, TimeSpan.Zero),
                        IsDirtyPendingUpload: inQueue || metaDirty,
                        IsLockedByOpenHandle: locked));
                }
                catch
                {
                    // Skip transient files removed mid-scan
                }
            }
        }

        return results;
    }

    /// <summary>
    /// Reads Rclone's vfsMeta JSON sidecar to verify whether `"Dirty": true` is set.
    /// If a metadata file exists and has `"Dirty": true` OR cannot be cleanly parsed,
    /// returns true (conservative safety protection so incomplete uploads are NEVER deleted).
    /// </summary>
    public static bool IsMetaMarkedDirty(string? metaFilePath)
    {
        if (string.IsNullOrWhiteSpace(metaFilePath) || !File.Exists(metaFilePath))
        {
            return false;
        }

        try
        {
            using var fs = new FileStream(metaFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var doc = JsonDocument.Parse(fs);
            if (doc.RootElement.TryGetProperty("Dirty", out var dirtyProp))
            {
                return dirtyProp.ValueKind == JsonValueKind.True;
            }
            if (doc.RootElement.TryGetProperty("dirty", out var dirtyLower))
            {
                return dirtyLower.ValueKind == JsonValueKind.True;
            }
            return false;
        }
        catch
        {
            // Conservative protection: if metadata is locked or mid-write, treat as dirty!
            return true;
        }
    }

    private static bool IsFileLocked(string filePath)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return false;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }
}
