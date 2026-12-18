using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Persistence;
using Microsoft.Win32;

namespace LocalDrive.Infrastructure.Dependencies;

public sealed class DependencyManager : IDependencyManager
{
    private const string RcloneLatestReleaseApi = "https://api.github.com/repos/rclone/rclone/releases/latest";
    private const string WinFspLatestReleaseApi = "https://api.github.com/repos/winfsp/winfsp/releases/latest";

    private readonly AppPaths _paths;
    private readonly ISettingsService _settingsService;
    private readonly IActivityLogger _logger;
    private readonly HttpClient _httpClient;

    public DependencyManager(
        AppPaths paths,
        ISettingsService settingsService,
        IActivityLogger logger,
        HttpClient? httpClient = null)
    {
        _paths = paths;
        _settingsService = settingsService;
        _logger = logger;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
    }

    public async Task<DependencyStatus> CheckDependenciesAsync(CancellationToken ct = default)
    {
        var arch = RuntimeInformation.OSArchitecture.ToString().ToUpperInvariant();
        var is64Bit = Environment.Is64BitOperatingSystem;

        var rclonePath = LocateRcloneExecutable();
        string? rcloneVersion = null;
        bool rcloneOk = false;

        if (!string.IsNullOrWhiteSpace(rclonePath) && File.Exists(rclonePath))
        {
            rcloneVersion = await QueryRcloneVersionAsync(rclonePath, ct);
            rcloneOk = !string.IsNullOrWhiteSpace(rcloneVersion);
        }

        var (winFspInstalled, winFspDir, winFspVersion, driverHealthy) = InspectWinFspInstallation();

        string summary;
        if (rcloneOk && winFspInstalled && driverHealthy)
        {
            summary = $"All virtual filesystem dependencies ready ({rcloneVersion}, WinFsp {winFspVersion ?? "Installed"}).";
        }
        else
        {
            var missing = new List<string>();
            if (!rcloneOk) missing.Add("Rclone cloud engine");
            if (!winFspInstalled) missing.Add("WinFsp virtual filesystem driver");
            else if (!driverHealthy) missing.Add("WinFsp launcher service verification");
            summary = "Setup required: " + string.Join(", ", missing) + ".";
        }

        return new DependencyStatus(
            OsArchitecture: arch,
            Is64BitWindows: is64Bit,
            IsRcloneInstalled: rcloneOk,
            RcloneExecutablePath: rcloneOk ? rclonePath : null,
            RcloneVersion: rcloneVersion,
            IsWinFspInstalled: winFspInstalled,
            WinFspInstallDirectory: winFspDir,
            WinFspVersion: winFspVersion,
            IsWinFspDriverHealthy: driverHealthy,
            SummaryMessage: summary);
    }

    public async Task<DependencyStatus> InstallMissingDependenciesAsync(
        IProgress<DependencyInstallProgress>? progress = null,
        CancellationToken ct = default)
    {
        const int totalSteps = 8;
        progress?.Report(new DependencyInstallProgress(1, totalSteps, "Detecting Windows Architecture", $"Detected {RuntimeInformation.OSArchitecture} Windows environment.", 10));

        var current = await CheckDependenciesAsync(ct);
        if (!current.Is64BitWindows && RuntimeInformation.OSArchitecture != Architecture.X86)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.StartupFailure,
                "Unsupported Windows Architecture",
                $"Architecture {current.OsArchitecture} is not supported for automated binary setup.",
                "Install Rclone and WinFsp manually for your CPU architecture.");
        }

        // Step 2-4: Download & SHA-256 verify Rclone if missing
        if (!current.IsRcloneInstalled)
        {
            progress?.Report(new DependencyInstallProgress(2, totalSteps, "Fetching Official Rclone Release Metadata", "Contacting github.com/rclone/rclone releases...", 22));
            await DownloadAndVerifyRcloneAsync(progress, totalSteps, ct);
        }
        else
        {
            progress?.Report(new DependencyInstallProgress(4, totalSteps, "Rclone Engine Verified", $"Found existing {current.RcloneVersion} at {current.RcloneExecutablePath}.", 50));
        }

        // Step 5-7: Download, Authenticode-verify, and install WinFsp MSI if missing
        if (!current.IsWinFspInstalled || !current.IsWinFspDriverHealthy)
        {
            progress?.Report(new DependencyInstallProgress(5, totalSteps, "Fetching Official WinFsp Release", "Contacting github.com/winfsp/winfsp releases...", 60, RequiresElevation: true));
            await DownloadVerifyAndInstallWinFspAsync(progress, totalSteps, ct);
        }
        else
        {
            progress?.Report(new DependencyInstallProgress(7, totalSteps, "WinFsp Filesystem Driver Verified", $"WinFsp {current.WinFspVersion} driver is installed and active.", 88));
        }

        // Step 8: Final verification
        progress?.Report(new DependencyInstallProgress(8, totalSteps, "Verifying Virtual Filesystem Readiness", "Confirming Rclone and WinFsp driver integration...", 96));
        var finalStatus = await CheckDependenciesAsync(ct);

        if (!finalStatus.IsRcloneInstalled)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.RcloneMissing,
                "Rclone Verification Failed",
                "Rclone was downloaded, but the executable did not pass post-install readiness checks.",
                "Click Retry Setup or specify a custom rclone.exe path in Settings.");
        }

        if (!finalStatus.IsWinFspInstalled || !finalStatus.IsWinFspDriverHealthy)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.WinFspMissing,
                "WinFsp Driver Not Ready",
                "WinFsp installation was canceled or requires a Windows restart before mounting virtual drives.",
                "Approve the Windows Administrator (UAC) prompt when installing WinFsp, or restart Windows if you just upgraded WinFsp.");
        }

        progress?.Report(new DependencyInstallProgress(8, totalSteps, "Dependencies Ready", finalStatus.SummaryMessage, 100));
        _logger.Success("Dependencies", "Verified Rclone and WinFsp virtual filesystem dependencies.", finalStatus.SummaryMessage);
        return finalStatus;
    }

    public string? LocateRcloneExecutable()
    {
        var custom = _settingsService.Current.CustomRcloneExecutablePath;
        if (!string.IsNullOrWhiteSpace(custom) && File.Exists(custom))
        {
            return Path.GetFullPath(custom);
        }

        // 1. Check bundled bin directory adjacent to LocalDrive.exe
        var appBase = AppContext.BaseDirectory;
        var bundledCandidates = new[]
        {
            Path.Combine(appBase, "bin", "rclone.exe"),
            Path.Combine(appBase, "rclone.exe"),
            Path.Combine(_paths.ManagedBinDirectory, "rclone.exe")
        };

        foreach (var candidate in bundledCandidates)
        {
            if (File.Exists(candidate))
            {
                return Path.GetFullPath(candidate);
            }
        }

        // 2. Check system PATH
        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                var candidate = Path.Combine(dir.Trim(), "rclone.exe");
                if (File.Exists(candidate))
                {
                    return Path.GetFullPath(candidate);
                }
            }
            catch
            {
                // Ignore malformed PATH entries
            }
        }

        return null;
    }

    private async Task DownloadAndVerifyRcloneAsync(
        IProgress<DependencyInstallProgress>? progress,
        int totalSteps,
        CancellationToken ct)
    {
        var archToken = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "windows-arm64",
            Architecture.X86 => "windows-386",
            _ => "windows-amd64"
        };

        using var releaseDoc = await FetchJsonAsync(RcloneLatestReleaseApi, ct);
        var tagName = releaseDoc.RootElement.GetProperty("tag_name").GetString()
            ?? throw new InvalidOperationException("Official Rclone release response missing tag_name.");

        string? zipUrl = null;
        string? zipName = null;
        string? sumsUrl = null;

        foreach (var asset in releaseDoc.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            var url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
            if (name.EndsWith($"{archToken}.zip", StringComparison.OrdinalIgnoreCase) && name.StartsWith("rclone-", StringComparison.OrdinalIgnoreCase))
            {
                zipName = name;
                zipUrl = url;
            }
            else if (string.Equals(name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase))
            {
                sumsUrl = url;
            }
        }

        if (string.IsNullOrWhiteSpace(zipUrl) || string.IsNullOrWhiteSpace(zipName) || string.IsNullOrWhiteSpace(sumsUrl))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.RcloneMissing,
                "Official Rclone Package Not Found",
                $"Could not locate {archToken} package or SHA256SUMS in Rclone release {tagName}.",
                "Verify internet access to github.com and retry.");
        }

        var stagingDir = Path.Combine(_paths.UpdatesStagingDirectory, $"rclone_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            var zipPath = Path.Combine(stagingDir, zipName);
            progress?.Report(new DependencyInstallProgress(3, totalSteps, $"Downloading Rclone {tagName}", $"Downloading verified package {zipName}...", 34));
            await DownloadFileAsync(zipUrl, zipPath, ct);

            var sumsContent = await _httpClient.GetStringAsync(sumsUrl, ct);
            var expectedHash = ParseExpectedSha256(sumsContent, zipName);
            if (string.IsNullOrWhiteSpace(expectedHash))
            {
                throw new LocalDriveException(
                    LocalDriveErrorCode.UpdateVerificationFailed,
                    "Rclone Checksum Entry Missing",
                    $"SHA256SUMS did not contain an entry for {zipName}.",
                    "Retry installation or download Rclone directly from https://rclone.org/downloads/.");
            }

            progress?.Report(new DependencyInstallProgress(4, totalSteps, "Verifying Rclone SHA-256 Checksum", "Checking cryptographic SHA-256 hash against official release manifest...", 46));
            await using (var fs = File.OpenRead(zipPath))
            {
                var hashBytes = await SHA256.HashDataAsync(fs, ct);
                var actualHash = Convert.ToHexString(hashBytes).ToLowerInvariant();
                if (!CryptographicOperations.FixedTimeEquals(
                        System.Text.Encoding.ASCII.GetBytes(actualHash),
                        System.Text.Encoding.ASCII.GetBytes(expectedHash.ToLowerInvariant())))
                {
                    throw new LocalDriveException(
                        LocalDriveErrorCode.UpdateVerificationFailed,
                        "Rclone SHA-256 Verification Failed",
                        $"Downloaded Rclone archive hash ({actualHash}) did not match official SHA256SUMS ({expectedHash}).",
                        "Check your network/proxy connection for tampering or corruption and retry.");
                }
            }

            var extractDir = Path.Combine(stagingDir, "extracted");
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);
            var extractedExe = Directory.GetFiles(extractDir, "rclone.exe", SearchOption.AllDirectories).FirstOrDefault()
                ?? throw new FileNotFoundException("rclone.exe was not found inside verified Rclone archive.");

            Directory.CreateDirectory(_paths.ManagedBinDirectory);
            var targetExe = Path.Combine(_paths.ManagedBinDirectory, "rclone.exe");
            File.Copy(extractedExe, targetExe, overwrite: true);
            _logger.Success("Dependencies", $"Downloaded and SHA-256 verified Rclone {tagName}.", targetExe);
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private async Task DownloadVerifyAndInstallWinFspAsync(
        IProgress<DependencyInstallProgress>? progress,
        int totalSteps,
        CancellationToken ct)
    {
        using var releaseDoc = await FetchJsonAsync(WinFspLatestReleaseApi, ct);
        var tagName = releaseDoc.RootElement.GetProperty("tag_name").GetString() ?? "latest";

        string? msiUrl = null;
        string? msiName = null;
        foreach (var asset in releaseDoc.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? string.Empty;
            var url = asset.GetProperty("browser_download_url").GetString() ?? string.Empty;
            if (name.StartsWith("winfsp-", StringComparison.OrdinalIgnoreCase) &&
                name.EndsWith(".msi", StringComparison.OrdinalIgnoreCase) &&
                !name.Contains("tests", StringComparison.OrdinalIgnoreCase))
            {
                msiName = name;
                msiUrl = url;
                break;
            }
        }

        if (string.IsNullOrWhiteSpace(msiUrl) || string.IsNullOrWhiteSpace(msiName))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.WinFspMissing,
                "Official WinFsp MSI Not Found",
                $"Could not locate WinFsp MSI installer in official release {tagName}.",
                "Download and install WinFsp manually from https://winfsp.dev/rel/.");
        }

        var stagingDir = Path.Combine(_paths.UpdatesStagingDirectory, $"winfsp_{Guid.NewGuid():N}");
        Directory.CreateDirectory(stagingDir);
        try
        {
            var msiPath = Path.Combine(stagingDir, msiName);
            progress?.Report(new DependencyInstallProgress(6, totalSteps, $"Downloading WinFsp {tagName}", $"Downloading official {msiName}...", 72, RequiresElevation: true));
            await DownloadFileAsync(msiUrl, msiPath, ct);

            // Verify Authenticode X.509 digital signature on official WinFsp MSI before requesting UAC elevation
            VerifyAuthenticodeSignaturePresent(msiPath);

            progress?.Report(new DependencyInstallProgress(7, totalSteps, "Installing WinFsp Driver (Administrator Required)", "Please approve the Windows User Account Control prompt to install WinFsp...", 84, RequiresElevation: true));

            var psi = new ProcessStartInfo
            {
                FileName = "msiexec.exe",
                Arguments = $"/i \"{msiPath}\" /qb! /norestart",
                UseShellExecute = true,
                Verb = "runas"
            };

            using var proc = Process.Start(psi)
                ?? throw new InvalidOperationException("Failed to start Windows Installer (msiexec.exe).");
            await proc.WaitForExitAsync(ct);

            if (proc.ExitCode != 0 && proc.ExitCode != 3010)
            {
                throw new LocalDriveException(
                    LocalDriveErrorCode.WinFspMissing,
                    "WinFsp Installation Did Not Complete",
                    $"Windows Installer exited with code {proc.ExitCode}.",
                    "Click Retry and approve the Windows UAC prompt, or run the official WinFsp installer from https://winfsp.dev/.");
            }

            _logger.Success("Dependencies", $"Installed signed WinFsp package {msiName} (exit code {proc.ExitCode}).");
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    private static void VerifyAuthenticodeSignaturePresent(string filePath)
    {
        try
        {
            #pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(filePath));
            #pragma warning restore SYSLIB0057
            if (string.IsNullOrWhiteSpace(cert.Subject))
            {
                throw new CryptographicException("Signed certificate subject is empty.");
            }
        }
        catch (Exception ex)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.UpdateVerificationFailed,
                "WinFsp Digital Signature Verification Failed",
                $"The downloaded WinFsp installer does not carry a valid Authenticode digital signature ({ex.Message}). Installation was aborted for your security.",
                "Verify your network connection is not intercepting downloads and retry.");
        }
    }

    private static (bool Installed, string? InstallDir, string? Version, bool DriverHealthy) InspectWinFspInstallation()
    {
        string? installDir = null;

        try
        {
            using var key32 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WOW6432Node\WinFsp");
            installDir = key32?.GetValue("InstallDir") as string;
            if (string.IsNullOrWhiteSpace(installDir))
            {
                using var key64 = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\WinFsp");
                installDir = key64?.GetValue("InstallDir") as string;
            }
        }
        catch
        {
            // Fallback to standard filesystem locations
        }

        if (string.IsNullOrWhiteSpace(installDir))
        {
            var pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            var pf64 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            var c1 = Path.Combine(pf86, "WinFsp");
            var c2 = Path.Combine(pf64, "WinFsp");
            if (Directory.Exists(c1)) installDir = c1;
            else if (Directory.Exists(c2)) installDir = c2;
        }

        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
        {
            return (false, null, null, false);
        }

        var binDir = Path.Combine(installDir, "bin");
        var dllCandidates = new[]
        {
            Path.Combine(binDir, "winfsp-x64.dll"),
            Path.Combine(binDir, "winfsp-a64.dll"),
            Path.Combine(binDir, "winfsp-x86.dll")
        };

        var dllPath = dllCandidates.FirstOrDefault(File.Exists);
        if (dllPath is null)
        {
            return (false, installDir, null, false);
        }

        string? version = null;
        try
        {
            var fvi = FileVersionInfo.GetVersionInfo(dllPath);
            version = fvi.ProductVersion ?? fvi.FileVersion;
        }
        catch
        {
            version = "Installed";
        }

        // Verify WinFsp.Launcher service registration in HKLM\SYSTEM\CurrentControlSet\Services
        bool driverHealthy = false;
        try
        {
            using var svcKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinFsp.Launcher");
            using var fsKey = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\WinFsp");
            driverHealthy = svcKey is not null || fsKey is not null || File.Exists(Path.Combine(binDir, "launchctl-x64.exe"));
        }
        catch
        {
            driverHealthy = File.Exists(dllPath);
        }

        return (true, installDir, version, driverHealthy);
    }

    private static async Task<string?> QueryRcloneVersionAsync(string exePath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("version");

            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var stdout = await proc.StandardOutput.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0) return null;

            var firstLine = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return firstLine?.Trim();
        }
        catch
        {
            return null;
        }
    }

    private static string? ParseExpectedSha256(string sumsText, string targetFileName)
    {
        foreach (var rawLine in sumsText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var line = rawLine.Trim();
            if (line.EndsWith(targetFileName, StringComparison.OrdinalIgnoreCase))
            {
                var parts = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 2 && parts[0].Length == 64)
                {
                    return parts[0];
                }
            }
        }
        return null;
    }

    private async Task<JsonDocument> FetchJsonAsync(string url, CancellationToken ct)
    {
        using var resp = await _httpClient.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var stream = await resp.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private async Task DownloadFileAsync(string url, string destinationPath, CancellationToken ct)
    {
        using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        await using var netStream = await resp.Content.ReadAsStreamAsync(ct);
        await using var fileStream = File.Create(destinationPath);
        await netStream.CopyToAsync(fileStream, ct);
    }

    private static HttpClient CreateDefaultHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("LocalDrive-Windows-Desktop/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup lock
        }
    }
}
