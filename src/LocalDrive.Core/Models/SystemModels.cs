namespace LocalDrive.Core.Models;

public enum LogSeverity
{
    Info,
    Success,
    Warning,
    Error
}

public sealed record ActivityLogEntry(
    long Id,
    DateTimeOffset TimestampUtc,
    LogSeverity Severity,
    string Category,
    string Summary,
    string? Details = null)
{
    public string LocalTimestampFormatted => TimestampUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
}

public sealed class AppSettings
{
    public const string DefaultGitHubRepository = "ngounbunlux52-sudo/LocalDrive";

    public string GlobalCacheDirectory { get; set; } = string.Empty;
    public long DefaultCacheSizeTargetBytes { get; set; } = 2L * 1024 * 1024 * 1024; // 2 GB
    public long DefaultMinFreeSpaceBytes { get; set; } = 10L * 1024 * 1024 * 1024;   // 10 GB
    public int MaxConcurrentTransfers { get; set; } = 4;
    public int GlobalBandwidthLimitKbps { get; set; } = 0; // 0 = unlimited
    public double ProviderTpsLimit { get; set; } = 8.0;
    public int MaxAutomaticRetries { get; set; } = 5;
    public bool MinimizeToTrayOnClose { get; set; } = true;
    public bool StartMinimizedToTray { get; set; } = false;
    public bool LaunchOnWindowsStartup { get; set; } = false;
    public bool RestoreMountedDrivesOnStartup { get; set; } = true;
    public bool DefaultNewDrivesReadOnly { get; set; } = true;
    public bool WarnOnWritableExplorerDeletes { get; set; } = true;
    public bool EnableAutomaticUpdateCheck { get; set; } = true;
    public string GitHubUpdateRepository { get; set; } = DefaultGitHubRepository;
    public string? CustomRcloneExecutablePath { get; set; }
    public string ThemePreference { get; set; } = "ClassicOrange";
    public bool HasCompletedFirstRunSetup { get; set; }
}

public sealed record DependencyStatus(
    string OsArchitecture,
    bool Is64BitWindows,
    bool IsRcloneInstalled,
    string? RcloneExecutablePath,
    string? RcloneVersion,
    bool IsWinFspInstalled,
    string? WinFspInstallDirectory,
    string? WinFspVersion,
    bool IsWinFspDriverHealthy,
    string SummaryMessage)
{
    public bool AllReady => IsRcloneInstalled && IsWinFspInstalled && IsWinFspDriverHealthy;
}

public sealed record DependencyInstallProgress(
    int StepNumber,
    int TotalSteps,
    string StageTitle,
    string DetailMessage,
    double PercentComplete,
    bool RequiresElevation = false);

public sealed record ReleaseUpdateInfo(
    string CurrentVersion,
    string LatestVersion,
    bool IsUpdateAvailable,
    string ReleaseTitle,
    string ReleaseNotesMarkdown,
    DateTimeOffset PublishedUtc,
    string? InstallerDownloadUrl,
    string? ExpectedSha256Hash,
    long? InstallerSizeBytes,
    string HtmlReleaseUrl);
