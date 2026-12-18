using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;

namespace LocalDrive.Infrastructure.Rclone;

/// <summary>
/// Dynamically constructs safe, discrete ArgumentList entries for `rclone mount`
/// supporting on-demand VFS streaming, cache limits, min-free-space protection,
/// volume naming, read-only protection, network/fixed drive presentation, and localhost RC control.
/// </summary>
public static class RcloneMountArgumentBuilder
{
    public static IReadOnlyList<string> BuildMountArguments(
        CloudAccount account,
        MountConfiguration mountConfig,
        string rcloneConfigFilePath,
        string resolvedCacheDirectory,
        int localhostRcPort,
        string rcUsername,
        string rcPassword)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(mountConfig);

        var remoteSubFolder = !string.IsNullOrWhiteSpace(mountConfig.CloudRootFolder)
            ? mountConfig.CloudRootFolder
            : account.DefaultRootFolder;

        var remoteSpec = BuildRemoteMountTarget(account.RcloneRemoteName, remoteSubFolder);
        var driveTarget = $"{char.ToUpperInvariant(mountConfig.DriveLetter)}:";
        var safeVolName = DriveLetterValidator.SanitizeVolumeName(mountConfig.VolumeName, account.DisplayName);

        var args = new List<string>
        {
            "mount",
            remoteSpec,
            driveTarget,
            "--config", rcloneConfigFilePath,
            "--cache-dir", resolvedCacheDirectory,

            // Critical On-Demand Streaming Configuration:
            // Only metadata/directory entries are fetched when browsing; file byte ranges stream on-demand
            // and writes stage safely in VFS write-back cache before uploading to the remote account.
            "--vfs-cache-mode", "full",
            "--vfs-cache-max-size", ByteFormatter.ToRcloneSizeArgument(mountConfig.CacheSizeTargetBytes),
            "--vfs-cache-min-free-space", ByteFormatter.ToRcloneSizeArgument(mountConfig.MinFreeDiskSpaceBytes),
            "--vfs-cache-max-age", "72h",
            "--vfs-handle-caching", "1s",
            "--vfs-write-back", "1s",
            "--vfs-read-chunk-size", "32M",
            "--vfs-read-chunk-size-limit", "512M",
            "--dir-cache-time", "5m",
            "--poll-interval", "30s",
            "--attr-timeout", "1s",
            "--volname", safeVolName,

            // Authenticated Localhost-Only Remote Control API
            "--rc",
            "--rc-addr", $"127.0.0.1:{localhostRcPort}",
            "--rc-user", rcUsername,
            "--rc-pass", rcPassword,

            // Automatic retries and rate-limit resilience
            "--retries", "5",
            "--low-level-retries", "10"
        };

        if (mountConfig.IsReadOnly)
        {
            args.Add("--read-only");
        }

        if (mountConfig.PresentAsNetworkDrive)
        {
            args.Add("--network-mode");
        }

        if (mountConfig.BandwidthLimitKbps is > 0)
        {
            args.Add("--bwlimit");
            args.Add($"{mountConfig.BandwidthLimitKbps.Value}k");
        }

        return args;
    }

    public static string BuildRemoteMountTarget(string remoteName, string? cloudRootFolder)
    {
        var cleanRemote = remoteName.Trim().TrimEnd(':');
        if (string.IsNullOrWhiteSpace(cloudRootFolder))
        {
            return $"{cleanRemote}:";
        }

        var cleanFolder = cloudRootFolder.Trim().Trim('/', '\\').Replace('\\', '/');
        return string.IsNullOrEmpty(cleanFolder)
            ? $"{cleanRemote}:"
            : $"{cleanRemote}:{cleanFolder}";
    }
}
