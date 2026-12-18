using System.Text;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Security;

namespace LocalDrive.Infrastructure.Logging;

public sealed class ActivityLogger : IActivityLogger
{
    private readonly LocalDriveDatabase _database;

    public event EventHandler<ActivityLogEntry>? EntryAdded;

    public ActivityLogger(LocalDriveDatabase database)
    {
        _database = database;
    }

    public void Log(LogSeverity severity, string category, string summary, string? details = null)
    {
        var safeCategory = string.IsNullOrWhiteSpace(category) ? "General" : category.Trim();
        var safeSummary = SensitiveLogRedactor.Redact(summary);
        var safeDetails = details is null ? null : SensitiveLogRedactor.Redact(details);

        try
        {
            var entry = _database.InsertLogEntrySync(severity, safeCategory, safeSummary, safeDetails);
            EntryAdded?.Invoke(this, entry);
        }
        catch
        {
            // Never crash foreground execution due to logging failure
        }
    }

    public void Info(string category, string summary, string? details = null) =>
        Log(LogSeverity.Info, category, summary, details);

    public void Success(string category, string summary, string? details = null) =>
        Log(LogSeverity.Success, category, summary, details);

    public void Warn(string category, string summary, string? details = null) =>
        Log(LogSeverity.Warning, category, summary, details);

    public void Error(string category, string summary, Exception? ex = null) =>
        Log(LogSeverity.Error, category, summary, ex is null ? null : $"{ex.GetType().Name}: {ex.Message}");

    public Task<IReadOnlyList<ActivityLogEntry>> GetRecentEntriesAsync(
        int maxCount = 250,
        LogSeverity? minSeverity = null,
        string? searchFilter = null,
        CancellationToken ct = default) =>
        _database.QueryLogsAsync(maxCount, minSeverity, searchFilter, ct);

    public Task ClearHistoryAsync(CancellationToken ct = default) =>
        _database.ClearLogsAsync(ct);

    public async Task ExportLogsAsync(string destinationFilePath, CancellationToken ct = default)
    {
        var entries = await _database.QueryLogsAsync(5000, null, null, ct);
        var sb = new StringBuilder();
        sb.AppendLine("# LocalDrive Redacted Diagnostic & Activity Log");
        sb.AppendLine($"# Exported UTC: {DateTimeOffset.UtcNow:O}");
        sb.AppendLine();

        foreach (var entry in entries.OrderBy(e => e.Id))
        {
            sb.AppendLine($"[{entry.TimestampUtc:O}] [{entry.Severity.ToString().ToUpperInvariant()}] [{entry.Category}] {entry.Summary}");
            if (!string.IsNullOrWhiteSpace(entry.Details))
            {
                sb.AppendLine($"    Details: {entry.Details}");
            }
        }

        await File.WriteAllTextAsync(destinationFilePath, sb.ToString(), Encoding.UTF8, ct);
    }
}
