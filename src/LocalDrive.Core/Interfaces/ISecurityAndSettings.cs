using LocalDrive.Core.Models;

namespace LocalDrive.Core.Interfaces;

public interface ISecretStore
{
    void SaveSecret(string key, string plaintextSecret);
    string? GetSecret(string key);
    void DeleteSecret(string key);
    bool HasSecret(string key);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    event EventHandler<AppSettings>? SettingsChanged;
    Task<AppSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
}

public interface IActivityLogger
{
    event EventHandler<ActivityLogEntry>? EntryAdded;
    void Log(LogSeverity severity, string category, string summary, string? details = null);
    void Info(string category, string summary, string? details = null);
    void Success(string category, string summary, string? details = null);
    void Warn(string category, string summary, string? details = null);
    void Error(string category, string summary, Exception? ex = null);
    Task<IReadOnlyList<ActivityLogEntry>> GetRecentEntriesAsync(int maxCount = 250, LogSeverity? minSeverity = null, string? searchFilter = null, CancellationToken ct = default);
    Task ClearHistoryAsync(CancellationToken ct = default);
    Task ExportLogsAsync(string destinationFilePath, CancellationToken ct = default);
}

public interface IStartupRegistrationService
{
    bool IsRegisteredForStartup();
    void SetStartupRegistration(bool enabled, string executablePath, string arguments = "--minimized");
}
