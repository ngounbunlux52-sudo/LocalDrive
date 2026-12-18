using System.Diagnostics;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Files;

public sealed class FileManagerService : IFileManagerService
{
    private readonly AppPaths _paths;
    private readonly IRcloneClient _rcloneClient;
    private readonly ITransferManager _transferManager;
    private readonly ICacheManager _cacheManager;
    private readonly ISettingsService _settingsService;
    private readonly IActivityLogger _logger;

    public FileManagerService(
        AppPaths paths,
        IRcloneClient rcloneClient,
        ITransferManager transferManager,
        ICacheManager cacheManager,
        ISettingsService settingsService,
        IActivityLogger logger)
    {
        _paths = paths;
        _rcloneClient = rcloneClient;
        _transferManager = transferManager;
        _cacheManager = cacheManager;
        _settingsService = settingsService;
        _logger = logger;
    }

    public async Task<IReadOnlyList<CloudFileItem>> BrowseAsync(CloudAccount account, string relativeFolder, CancellationToken ct = default)
    {
        var remoteSpec = account.BuildRemotePath(relativeFolder);
        var items = await _rcloneClient.ListDirectoryAsync(remoteSpec, recursive: false, ct);
        var pins = await _cacheManager.GetOfflinePinnedItemsAsync(account.Id, ct);
        var pinnedSet = pins.Select(p => p.RemoteRelativePath.Trim('/')).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var prefix = string.IsNullOrWhiteSpace(relativeFolder) ? string.Empty : relativeFolder.Trim('/') + "/";
        foreach (var item in items)
        {
            var fullRel = (prefix + item.Name).Trim('/');
            item.IsPinnedOffline = pinnedSet.Contains(fullRel);
        }
        return items;
    }

    public async Task<IReadOnlyList<CloudFileItem>> SearchAsync(CloudAccount account, string relativeFolder, string query, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return await BrowseAsync(account, relativeFolder, ct);
        }

        var remoteSpec = account.BuildRemotePath(relativeFolder);
        var all = await _rcloneClient.ListDirectoryAsync(remoteSpec, recursive: true, ct);
        var trimmedQuery = query.Trim();

        return all
            .Where(i => i.Name.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) ||
                        i.RelativePath.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase))
            .Take(500)
            .ToArray();
    }

    public async Task CreateFolderAsync(CloudAccount account, string parentRelativeFolder, string newFolderName, CancellationToken ct = default)
    {
        var check = WindowsFilenameValidator.Validate(newFolderName);
        if (!check.IsValid)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.UnsupportedWindowsFilename,
                "Invalid Windows Folder Name",
                check.ErrorMessage ?? "Folder name contains unsupported characters.",
                $"Try naming it '{check.SanitizedSuggestion}'.");
        }

        var targetRel = CombineRelative(parentRelativeFolder, newFolderName.Trim());
        await _rcloneClient.CreateDirectoryAsync(account.BuildRemotePath(targetRel), ct);
        _logger.Success("File Manager", $"Created folder '{newFolderName}' in {account.DisplayName}.");
    }

    public async Task RenameAsync(CloudAccount account, CloudFileItem item, string newName, CancellationToken ct = default)
    {
        var check = WindowsFilenameValidator.Validate(newName);
        if (!check.IsValid)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.UnsupportedWindowsFilename,
                "Invalid Windows File Name",
                check.ErrorMessage ?? "Name contains unsupported characters.",
                $"Try naming it '{check.SanitizedSuggestion}'.");
        }

        var parentDir = Path.GetDirectoryName(item.RelativePath.Replace('/', Path.DirectorySeparatorChar))?.Replace(Path.DirectorySeparatorChar, '/') ?? string.Empty;
        var destRel = CombineRelative(parentDir, newName.Trim());

        await _rcloneClient.RenameOrMoveItemAsync(
            account.BuildRemotePath(item.RelativePath),
            account.BuildRemotePath(destRel),
            item.IsDirectory,
            ct);

        _logger.Info("File Manager", $"Renamed '{item.Name}' to '{newName.Trim()}' on {account.DisplayName}.");
    }

    public async Task DeleteAsync(CloudAccount account, CloudFileItem item, CancellationToken ct = default)
    {
        await _rcloneClient.DeleteItemAsync(account.BuildRemotePath(item.RelativePath), item.IsDirectory, ct);
        _logger.Warn("File Manager", $"Deleted {(item.IsDirectory ? "folder" : "file")} '{item.Name}' from {account.DisplayName}.");
    }

    public async Task<TransferJob> EnqueueUploadAsync(CloudAccount account, string localFilePath, string targetRelativeFolder, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(localFilePath))
        {
            throw new ArgumentException("Local file or folder path cannot be empty.", nameof(localFilePath));
        }
        var isDir = Directory.Exists(localFilePath);
        if (!isDir && !File.Exists(localFilePath))
        {
            throw new FileNotFoundException($"Local item '{localFilePath}' does not exist or could not be accessed.", localFilePath);
        }
        var fileName = Path.GetFileName(localFilePath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var check = WindowsFilenameValidator.Validate(fileName);
        if (!check.IsValid)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.UnsupportedWindowsFilename,
                "Invalid Filename for Upload",
                check.ErrorMessage ?? "Unsupported Windows filename.",
                $"Rename the local item to '{check.SanitizedSuggestion}' before uploading.");
        }

        long totalBytes = isDir
            ? Directory.EnumerateFiles(localFilePath, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length)
            : new FileInfo(localFilePath).Length;

        var destRel = CombineRelative(targetRelativeFolder, fileName);
        var job = new TransferJob
        {
            FileName = isDir ? fileName + "/" : fileName,
            SourceDisplay = localFilePath,
            DestinationDisplay = $"{account.DisplayName}: /{destRel}",
            SourceRcloneSpec = localFilePath,
            DestinationRcloneSpec = account.BuildRemotePath(destRel),
            DestinationAccountId = account.Id,
            Direction = TransferDirection.Upload,
            TotalBytes = totalBytes
        };

        _logger.Info("File Manager", $"Queued upload '{fileName}' to {account.DisplayName}.");
        return await _transferManager.EnqueueJobAsync(job, ct);
    }

    public async Task<TransferJob> EnqueueDownloadAsync(CloudAccount account, CloudFileItem item, string localDestinationFolder, CancellationToken ct = default)
    {
        Directory.CreateDirectory(localDestinationFolder);
        var safeLocalName = WindowsFilenameValidator.Sanitize(item.Name);
        var localTarget = ResolveNonOverwritingLocalPath(localDestinationFolder, safeLocalName, item.IsDirectory);

        var job = new TransferJob
        {
            FileName = item.IsDirectory ? item.Name + "/" : item.Name,
            SourceDisplay = $"{account.DisplayName}: /{item.RelativePath}",
            DestinationDisplay = localTarget,
            SourceRcloneSpec = account.BuildRemotePath(item.RelativePath),
            DestinationRcloneSpec = localTarget,
            SourceAccountId = account.Id,
            Direction = TransferDirection.Download,
            TotalBytes = item.IsDirectory ? -1 : item.SizeBytes
        };

        _logger.Info("File Manager", $"Queued download '{item.Name}' from {account.DisplayName}.");
        return await _transferManager.EnqueueJobAsync(job, ct);
    }

    public async Task<TransferJob> EnqueueCopyOrMoveBetweenAccountsAsync(
        CloudAccount sourceAccount,
        CloudFileItem sourceItem,
        CloudAccount destinationAccount,
        string destinationRelativeFolder,
        bool moveAfterVerification,
        CancellationToken ct = default)
    {
        var destRel = CombineRelative(destinationRelativeFolder, sourceItem.Name);
        var job = new TransferJob
        {
            FileName = sourceItem.IsDirectory ? sourceItem.Name + "/" : sourceItem.Name,
            SourceDisplay = $"{sourceAccount.DisplayName}: /{sourceItem.RelativePath}",
            DestinationDisplay = $"{destinationAccount.DisplayName}: /{destRel}",
            SourceRcloneSpec = sourceAccount.BuildRemotePath(sourceItem.RelativePath),
            DestinationRcloneSpec = destinationAccount.BuildRemotePath(destRel),
            SourceAccountId = sourceAccount.Id,
            DestinationAccountId = destinationAccount.Id,
            Direction = moveAfterVerification ? TransferDirection.CloudToCloudVerifiedMove : TransferDirection.CloudToCloudCopy,
            // Never automatically delete original files without verification!
            DeleteSourceAfterVerification = moveAfterVerification,
            TotalBytes = sourceItem.IsDirectory ? -1 : sourceItem.SizeBytes
        };

        var actionName = moveAfterVerification ? "verified move" : "copy";
        _logger.Info("File Manager", $"Queued {actionName} of '{sourceItem.Name}' from {sourceAccount.DisplayName} to {destinationAccount.DisplayName}.");
        return await _transferManager.EnqueueJobAsync(job, ct);
    }

    public async Task<string> OpenCloudFileInWindowsAppAsync(
        CloudAccount account,
        CloudFileItem item,
        char? mountedDriveLetter,
        CancellationToken ct = default)
    {
        string localTargetPath;

        // 1. Prefer direct on-demand streaming via the active WinFsp virtual drive if mounted!
        if (mountedDriveLetter.HasValue)
        {
            var winRel = item.RelativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            var candidateVirtualPath = Path.Combine($"{char.ToUpperInvariant(mountedDriveLetter.Value)}:\\", winRel);
            if (File.Exists(candidateVirtualPath) || Directory.Exists(candidateVirtualPath))
            {
                localTargetPath = candidateVirtualPath;
                LaunchWithWindowsShell(localTargetPath);
                return localTargetPath;
            }
        }

        // 2. Check if already pinned offline
        var pins = await _cacheManager.GetOfflinePinnedItemsAsync(account.Id, ct);
        var existingPin = pins.FirstOrDefault(p => string.Equals(p.RemoteRelativePath.Trim('/'), item.RelativePath.Trim('/'), StringComparison.OrdinalIgnoreCase));
        if (existingPin is not null && File.Exists(existingPin.LocalOfflineFilePath))
        {
            LaunchWithWindowsShell(existingPin.LocalOfflineFilePath);
            return existingPin.LocalOfflineFilePath;
        }

        // 3. If drive is not currently mounted, fetch on-demand temporary preview copy
        var previewDir = Path.Combine(_paths.DefaultCacheDirectory, "app_open_preview", account.RcloneRemoteName);
        Directory.CreateDirectory(previewDir);
        localTargetPath = Path.Combine(previewDir, WindowsFilenameValidator.Sanitize(item.Name));

        var settings = _settingsService.Current;
        await _rcloneClient.CopyWithProgressAsync(
            account.BuildRemotePath(item.RelativePath),
            localTargetPath,
            isSingleFile: !item.IsDirectory,
            concurrency: 2,
            bandwidthLimitKbps: settings.GlobalBandwidthLimitKbps,
            tpsLimit: settings.ProviderTpsLimit,
            maxRetries: settings.MaxAutomaticRetries,
            progress: null,
            ct: ct);

        LaunchWithWindowsShell(localTargetPath);
        return localTargetPath;
    }

    public void OpenMountedDriveInExplorer(char driveLetter, string? relativeSubPath = null)
    {
        var root = $"{char.ToUpperInvariant(driveLetter)}:\\";
        var full = string.IsNullOrWhiteSpace(relativeSubPath)
            ? root
            : Path.Combine(root, relativeSubPath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar));

        if (!Directory.Exists(full))
        {
            full = root;
        }

        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{full}\"",
            UseShellExecute = true
        });
    }

    private static void LaunchWithWindowsShell(string path)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = path,
            UseShellExecute = true
        });
    }

    private static string ResolveNonOverwritingLocalPath(string directory, string safeName, bool isDirectory)
    {
        var candidate = Path.Combine(directory, safeName);
        if ((!isDirectory && !File.Exists(candidate)) || (isDirectory && !Directory.Exists(candidate)))
        {
            return candidate;
        }

        var stem = isDirectory ? safeName : Path.GetFileNameWithoutExtension(safeName);
        var ext = isDirectory ? string.Empty : Path.GetExtension(safeName);
        for (int i = 1; i <= 999; i++)
        {
            var next = Path.Combine(directory, $"{stem} ({i}){ext}");
            if ((!isDirectory && !File.Exists(next)) || (isDirectory && !Directory.Exists(next)))
            {
                return next;
            }
        }
        return Path.Combine(directory, $"{stem}_{Guid.NewGuid():N}"[..Math.Min(stem.Length + 9, 80)] + ext);
    }

    private static string CombineRelative(string? folder, string childName)
    {
        var left = folder?.Trim().Trim('/', '\\') ?? string.Empty;
        var right = childName.Trim().Trim('/', '\\');
        return string.IsNullOrEmpty(left) ? right : $"{left}/{right}";
    }
}
