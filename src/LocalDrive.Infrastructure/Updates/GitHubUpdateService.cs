using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Updates;

public sealed class GitHubUpdateService : IUpdateService
{
    private readonly AppPaths _paths;
    private readonly ISettingsService _settingsService;
    private readonly IMountManager _mountManager;
    private readonly IActivityLogger _logger;
    private readonly HttpClient _httpClient;

    public string CurrentVersion { get; }

    public GitHubUpdateService(
        AppPaths paths,
        ISettingsService settingsService,
        IMountManager mountManager,
        IActivityLogger logger,
        HttpClient? httpClient = null)
    {
        _paths = paths;
        _settingsService = settingsService;
        _mountManager = mountManager;
        _logger = logger;

        var asmVer = Assembly.GetEntryAssembly()?.GetName().Version ?? new Version(1, 0, 0);
        CurrentVersion = $"{asmVer.Major}.{asmVer.Minor}.{Math.Max(0, asmVer.Build)}";

        _httpClient = httpClient ?? CreateDefaultHttpClient();
    }

    public async Task<ReleaseUpdateInfo> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        var repo = string.IsNullOrWhiteSpace(_settingsService.Current.GitHubUpdateRepository)
            ? AppSettings.DefaultGitHubRepository
            : _settingsService.Current.GitHubUpdateRepository.Trim();
        var apiUrl = $"https://api.github.com/repos/{repo}/releases/latest";

        HttpResponseMessage resp;
        try
        {
            resp = await _httpClient.GetAsync(apiUrl, ct);
        }
        catch (Exception ex)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.NetworkDisconnected,
                "Could Not Reach GitHub Releases",
                $"Unable to check GitHub Releases for '{repo}': {ex.Message}",
                "Check your internet connection or verify the GitHub Update Repository setting.");
        }

        using (resp)
        {
            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return new ReleaseUpdateInfo(
                    CurrentVersion: CurrentVersion,
                    LatestVersion: CurrentVersion,
                    IsUpdateAvailable: false,
                    ReleaseTitle: $"LocalDrive v{CurrentVersion} (Up to Date)",
                    ReleaseNotesMarkdown: "No newer public release is published yet on the configured GitHub Releases repository.",
                    PublishedUtc: DateTimeOffset.UtcNow,
                    InstallerDownloadUrl: null,
                    ExpectedSha256Hash: null,
                    InstallerSizeBytes: null,
                    HtmlReleaseUrl: $"https://github.com/{repo}/releases");
            }

            resp.EnsureSuccessStatusCode();
            var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);
            var root = doc.RootElement;

            var tagName = (root.TryGetProperty("tag_name", out var tp) ? tp.GetString() : null) ?? CurrentVersion;
            var latestClean = tagName.TrimStart('v', 'V');
            var title = (root.TryGetProperty("name", out var np) ? np.GetString() : null) ?? $"LocalDrive {tagName}";
            var body = (root.TryGetProperty("body", out var bp) ? bp.GetString() : null) ?? "No release notes provided.";
            var htmlUrl = (root.TryGetProperty("html_url", out var hp) ? hp.GetString() : null) ?? $"https://github.com/{repo}/releases";
            var published = root.TryGetProperty("published_at", out var pp) && DateTimeOffset.TryParse(pp.GetString(), out var pd)
                ? pd
                : DateTimeOffset.UtcNow;

            string? installerUrl = null;
            long? installerSize = null;
            string? sumsAssetUrl = null;
            string installerFileName = "LocalDrive-Setup-Windows-x64.exe";

            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assets.EnumerateArray())
                {
                    var name = asset.TryGetProperty("name", out var an) ? (an.GetString() ?? string.Empty) : string.Empty;
                    var url = asset.TryGetProperty("browser_download_url", out var au) ? (au.GetString() ?? string.Empty) : string.Empty;
                    long sz = asset.TryGetProperty("size", out var asz) && asz.TryGetInt64(out var sv) ? sv : 0;

                    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                        (name.Contains("LocalDrive", StringComparison.OrdinalIgnoreCase) || name.Contains("Setup", StringComparison.OrdinalIgnoreCase)))
                    {
                        installerFileName = name;
                        installerUrl = url;
                        installerSize = sz;
                    }
                    else if (name.Contains("SHA256", StringComparison.OrdinalIgnoreCase))
                    {
                        sumsAssetUrl = url;
                    }
                }
            }

            string? expectedHash = ExtractSha256FromText(body, installerFileName);
            if (string.IsNullOrWhiteSpace(expectedHash) && !string.IsNullOrWhiteSpace(sumsAssetUrl))
            {
                try
                {
                    var sumsText = await _httpClient.GetStringAsync(sumsAssetUrl, ct);
                    expectedHash = ExtractSha256FromText(sumsText, installerFileName);
                }
                catch
                {
                    // Keep null if sums asset unreadable
                }
            }

            bool updateAvailable = IsNewerVersion(latestClean, CurrentVersion);
            return new ReleaseUpdateInfo(
                CurrentVersion: CurrentVersion,
                LatestVersion: latestClean,
                IsUpdateAvailable: updateAvailable,
                ReleaseTitle: title,
                ReleaseNotesMarkdown: body,
                PublishedUtc: published,
                InstallerDownloadUrl: installerUrl,
                ExpectedSha256Hash: expectedHash,
                InstallerSizeBytes: installerSize,
                HtmlReleaseUrl: htmlUrl);
        }
    }

    public async Task<string> DownloadAndVerifyUpdateAsync(
        ReleaseUpdateInfo releaseInfo,
        IProgress<double>? progressPercent = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(releaseInfo.InstallerDownloadUrl))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.UpdateVerificationFailed,
                "Installer Asset Unavailable",
                "This GitHub release does not contain a Windows x64 installer executable.",
                "Open the GitHub release page directly to review available assets.");
        }

        if (string.IsNullOrWhiteSpace(releaseInfo.ExpectedSha256Hash))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.UpdateVerificationFailed,
                "Release SHA-256 Checksum Missing",
                "For your security, LocalDrive requires an official SHA-256 hash manifest on the GitHub Release before running automatic updates.",
                "Verify the SHA256SUMS asset on the GitHub release.");
        }

        Directory.CreateDirectory(_paths.UpdatesStagingDirectory);
        var targetFile = Path.Combine(_paths.UpdatesStagingDirectory, $"LocalDrive-Setup-v{releaseInfo.LatestVersion}-x64.exe");

        using (var resp = await _httpClient.GetAsync(releaseInfo.InstallerDownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
        {
            resp.EnsureSuccessStatusCode();
            var totalLen = resp.Content.Headers.ContentLength ?? releaseInfo.InstallerSizeBytes ?? -1L;

            await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
            await using var outStream = File.Create(targetFile);

            var buffer = new byte[65536];
            long downloaded = 0;
            int read;
            while ((read = await netStream.ReadAsync(buffer, ct)) > 0)
            {
                await outStream.WriteAsync(buffer.AsMemory(0, read), ct);
                downloaded += read;
                if (totalLen > 0)
                {
                    progressPercent?.Report(Math.Clamp((double)downloaded / totalLen * 100.0, 0, 100));
                }
            }
        }

        // Strict SHA-256 verification
        await using (var verifyFs = File.OpenRead(targetFile))
        {
            var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(verifyFs, ct)).ToLowerInvariant();
            var expected = releaseInfo.ExpectedSha256Hash.Trim().ToLowerInvariant();

            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actualHash), Encoding.ASCII.GetBytes(expected)))
            {
                File.Delete(targetFile);
                throw new LocalDriveException(
                    LocalDriveErrorCode.UpdateVerificationFailed,
                    "Update Checksum Verification Failed",
                    $"Downloaded update SHA-256 ({actualHash}) did not match expected release hash ({expected}). The file was deleted.",
                    "Check your internet connection and retry downloading the update.");
            }
        }

        progressPercent?.Report(100);
        _logger.Success("Updates", $"Downloaded and SHA-256 verified LocalDrive v{releaseInfo.LatestVersion} installer.", targetFile);
        return targetFile;
    }

    public async Task LaunchVerifiedInstallerWithRecoveryAsync(string verifiedInstallerPath, CancellationToken ct = default)
    {
        if (!File.Exists(verifiedInstallerPath))
        {
            throw new FileNotFoundException("Verified installer file was not found.", verifiedInstallerPath);
        }

        // 1. Protect pending cloud uploads before installing update
        var pending = await _mountManager.GetAllPendingUploadsAsync(ct);
        if (pending.Count > 0)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.PendingUploadsBlockingUnmount,
                "Pending Cloud Uploads Detected",
                $"There are currently {pending.Count} file(s) uploading from virtual drives. LocalDrive paused update installation to prevent interrupting active uploads.",
                "Wait a few moments for pending uploads to complete, then click 'Install Verified Update'.");
        }

        // 2. Create full recovery snapshot of user state (accounts, encrypted rclone.conf, DPAPI vault, settings, transfer DB)
        var snapshotDir = CreatePreUpdateRecoverySnapshot();
        _logger.Info("Updates", $"Created pre-update recovery snapshot at '{snapshotDir}'. Unmounting drives cleanly before upgrade...");

        // 3. Safely unmount drives so no file locks remain
        await _mountManager.UnmountAllAsync(flushPendingUploadsFirst: true, ct);

        // 4. Launch verified Inno Setup installer in upgrade mode (preserves %LOCALAPPDATA%\LocalDrive user state!)
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = verifiedInstallerPath,
                Arguments = "/SILENT /CLOSEAPPLICATIONS /RESTARTAPPLICATIONS",
                UseShellExecute = true
            };
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            RestoreRecoverySnapshotIfCorrupted(snapshotDir);
            throw new LocalDriveException(
                LocalDriveErrorCode.UpdateVerificationFailed,
                "Update Launch Failed — State Recovered",
                $"Could not launch the update installer ({ex.Message}). Your existing installation and configuration remain intact.",
                "Run the downloaded installer manually from your Updates folder.");
        }
    }

    public string CreatePreUpdateRecoverySnapshot()
    {
        var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd_HHmmss");
        var snapDir = Path.Combine(_paths.RecoverySnapshotDirectory, $"pre_update_v{CurrentVersion}_{stamp}");
        Directory.CreateDirectory(snapDir);

        if (File.Exists(_paths.SettingsFilePath))
        {
            File.Copy(_paths.SettingsFilePath, Path.Combine(snapDir, "settings.json"), overwrite: true);
        }
        if (File.Exists(_paths.DatabasePath))
        {
            File.Copy(_paths.DatabasePath, Path.Combine(snapDir, "localdrive.db"), overwrite: true);
        }
        if (File.Exists(_paths.RcloneConfigPath))
        {
            var secSnap = Path.Combine(snapDir, "security");
            Directory.CreateDirectory(secSnap);
            File.Copy(_paths.RcloneConfigPath, Path.Combine(secSnap, "rclone.conf"), overwrite: true);
        }

        return snapDir;
    }

    public void RestoreRecoverySnapshotIfCorrupted(string snapshotDirectory)
    {
        try
        {
            var snapSettings = Path.Combine(snapshotDirectory, "settings.json");
            if (!File.Exists(_paths.SettingsFilePath) && File.Exists(snapSettings))
            {
                File.Copy(snapSettings, _paths.SettingsFilePath, overwrite: true);
            }

            var snapDb = Path.Combine(snapshotDirectory, "localdrive.db");
            if (!File.Exists(_paths.DatabasePath) && File.Exists(snapDb))
            {
                File.Copy(snapDb, _paths.DatabasePath, overwrite: true);
            }

            var snapConf = Path.Combine(snapshotDirectory, "security", "rclone.conf");
            if (!File.Exists(_paths.RcloneConfigPath) && File.Exists(snapConf))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_paths.RcloneConfigPath)!);
                File.Copy(snapConf, _paths.RcloneConfigPath, overwrite: true);
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Updates", "Rollback snapshot restore warning", ex);
        }
    }

    public static bool IsNewerVersion(string candidateVersion, string currentVersion)
    {
        var c1 = NormalizeVersion(candidateVersion);
        var c2 = NormalizeVersion(currentVersion);
        return Version.TryParse(c1, out var vNew) && Version.TryParse(c2, out var vCur) && vNew > vCur;
    }

    private static string NormalizeVersion(string raw)
    {
        var trimmed = raw.Trim().TrimStart('v', 'V');
        var dashIdx = trimmed.IndexOf('-');
        if (dashIdx > 0) trimmed = trimmed[..dashIdx];
        return trimmed;
    }

    private static string? ExtractSha256FromText(string text, string fileName)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        foreach (var line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Contains(fileName, StringComparison.OrdinalIgnoreCase))
            {
                var m = Regex.Match(line, @"\b([a-fA-F0-9]{64})\b");
                if (m.Success) return m.Groups[1].Value.ToLowerInvariant();
            }
        }

        var generic = Regex.Match(text, @"(?i)sha-?256\s*[:=]\s*`?([a-fA-F0-9]{64})`?");
        return generic.Success ? generic.Groups[1].Value.ToLowerInvariant() : null;
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LocalDrive-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }
}
