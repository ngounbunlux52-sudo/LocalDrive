using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Backups;

public sealed class BackupService : IBackupService
{
    private readonly LocalDriveDatabase _database;
    private readonly IAccountService _accountService;
    private readonly IRcloneClient _rcloneClient;
    private readonly ISettingsService _settingsService;
    private readonly IActivityLogger _logger;

    private readonly SemaphoreSlim _runLock = new(1, 1);
    private readonly CancellationTokenSource _schedulerCts = new();
    private Task? _schedulerTask;

    public event EventHandler? BackupsUpdated;

    public BackupService(
        LocalDriveDatabase database,
        IAccountService accountService,
        IRcloneClient rcloneClient,
        ISettingsService settingsService,
        IActivityLogger logger)
    {
        _database = database;
        _accountService = accountService;
        _rcloneClient = rcloneClient;
        _settingsService = settingsService;
        _logger = logger;
    }

    public Task InitializeSchedulerAsync(CancellationToken ct = default)
    {
        _schedulerTask ??= Task.Run(() => SchedulerLoopAsync(_schedulerCts.Token));
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<BackupJob>> GetBackupJobsAsync(CancellationToken ct = default) =>
        _database.LoadBackupJobsAsync(ct);

    public async Task<BackupJob> SaveBackupJobAsync(BackupJob job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (string.IsNullOrWhiteSpace(job.Name))
        {
            throw new ArgumentException("Backup job name cannot be empty.");
        }
        if (string.IsNullOrWhiteSpace(job.AccountId))
        {
            throw new ArgumentException("A connected cloud account is required for a backup job.");
        }
        if (string.IsNullOrWhiteSpace(job.LocalFolderPath))
        {
            throw new ArgumentException("Local or external drive folder path is required.");
        }

        try
        {
            job.LocalFolderPath = Path.GetFullPath(job.LocalFolderPath.Trim());
        }
        catch (Exception ex)
        {
            throw new ArgumentException($"Invalid local backup folder path: {ex.Message}", nameof(job));
        }

        job.NextScheduledRunUtc = ComputeNextScheduleUtc(job.Schedule, DateTimeOffset.UtcNow);
        await _database.UpsertBackupJobAsync(job, ct);
        _logger.Info("Backup", $"Saved backup job '{job.Name}' ({job.Direction}, schedule: {job.Schedule}).");
        BackupsUpdated?.Invoke(this, EventArgs.Empty);
        return job;
    }

    public async Task DeleteBackupJobAsync(string backupJobId, CancellationToken ct = default)
    {
        await _database.DeleteBackupJobAsync(backupJobId, ct);
        BackupsUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task RunBackupNowAsync(string backupJobId, CancellationToken ct = default)
    {
        var jobs = await _database.LoadBackupJobsAsync(ct);
        var job = jobs.FirstOrDefault(j => string.Equals(j.Id, backupJobId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Backup job '{backupJobId}' not found.");

        var account = await _accountService.GetAccountByIdAsync(job.AccountId, ct)
            ?? throw new InvalidOperationException("Connected cloud account for this backup job was not found.");

        await _runLock.WaitAsync(ct);
        try
        {
            job.LastStatus = BackupRunStatus.Running;
            job.CurrentProgressPercent = 0;
            job.LastSummaryMessage = "Copying files non-destructively...";
            await _database.UpsertBackupJobAsync(job, ct);
            BackupsUpdated?.Invoke(this, EventArgs.Empty);

            var cloudSpec = account.BuildRemotePath(job.CloudFolderPath);
            string sourceSpec;
            string destSpec;

            if (job.Direction == BackupDirection.LocalToCloud)
            {
                if (!Directory.Exists(job.LocalFolderPath))
                {
                    throw new DirectoryNotFoundException($"Local source folder '{job.LocalFolderPath}' does not exist.");
                }
                sourceSpec = job.LocalFolderPath;
                destSpec = cloudSpec;
            }
            else
            {
                Directory.CreateDirectory(job.LocalFolderPath);
                sourceSpec = cloudSpec;
                destSpec = job.LocalFolderPath;
            }

            var settings = _settingsService.Current;
            var progress = new Progress<RcloneProgressSnapshot>(snap =>
            {
                if (snap.TotalBytes > 0)
                {
                    job.CurrentProgressPercent = Math.Clamp((double)snap.TransferredBytes / snap.TotalBytes * 100.0, 0, 99);
                    BackupsUpdated?.Invoke(this, EventArgs.Empty);
                }
            });

            // Strictly non-destructive `rclone copy` (never deletes destination or source files!)
            await _rcloneClient.CopyWithProgressAsync(
                sourceSpec,
                destSpec,
                isSingleFile: false,
                concurrency: settings.MaxConcurrentTransfers,
                bandwidthLimitKbps: settings.GlobalBandwidthLimitKbps,
                tpsLimit: settings.ProviderTpsLimit,
                maxRetries: settings.MaxAutomaticRetries,
                progress: progress,
                ct: ct);

            if (job.VerifyIntegrityAfterCopy)
            {
                job.LastStatus = BackupRunStatus.Verifying;
                job.LastSummaryMessage = "Verifying backed-up files at destination...";
                await _database.UpsertBackupJobAsync(job, ct);
                BackupsUpdated?.Invoke(this, EventArgs.Empty);

                var verified = await _rcloneClient.VerifyMatchingAsync(sourceSpec, destSpec, isSingleFile: false, ct);
                if (!verified)
                {
                    throw new LocalDriveException(
                        LocalDriveErrorCode.UploadFailed,
                        "Backup Verification Mismatch",
                        "One or more backed-up files did not pass post-copy size verification.",
                        "Click Retry Backup to transfer and verify any remaining files.");
                }
            }

            job.LastStatus = BackupRunStatus.Succeeded;
            job.CurrentProgressPercent = 100;
            job.LastRunUtc = DateTimeOffset.UtcNow;
            job.NextScheduledRunUtc = ComputeNextScheduleUtc(job.Schedule, job.LastRunUtc.Value);
            job.LastSummaryMessage = job.VerifyIntegrityAfterCopy
                ? $"Backup completed and verified at {job.LastRunUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}."
                : $"Backup completed at {job.LastRunUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm}.";

            await _database.UpsertBackupJobAsync(job, CancellationToken.None);
            _logger.Success("Backup", $"Backup job '{job.Name}' completed successfully.", job.LastSummaryMessage);
            BackupsUpdated?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            job.LastStatus = BackupRunStatus.Failed;
            job.LastRunUtc = DateTimeOffset.UtcNow;
            job.LastSummaryMessage = $"Failed: {ex.Message}";
            await _database.UpsertBackupJobAsync(job, CancellationToken.None);
            _logger.Error("Backup", $"Backup job '{job.Name}' failed", ex);
            BackupsUpdated?.Invoke(this, EventArgs.Empty);
            throw;
        }
        finally
        {
            _runLock.Release();
        }
    }

    public async Task RestoreBackupAsync(string backupJobId, string? customRestoreTargetFolder = null, CancellationToken ct = default)
    {
        var jobs = await _database.LoadBackupJobsAsync(ct);
        var job = jobs.FirstOrDefault(j => string.Equals(j.Id, backupJobId, StringComparison.OrdinalIgnoreCase))
            ?? throw new KeyNotFoundException($"Backup job '{backupJobId}' not found.");

        var account = await _accountService.GetAccountByIdAsync(job.AccountId, ct)
            ?? throw new InvalidOperationException("Connected cloud account for this backup job was not found.");

        var cloudSpec = account.BuildRemotePath(job.CloudFolderPath);
        string sourceSpec;
        string destSpec;

        if (job.Direction == BackupDirection.LocalToCloud)
        {
            var restoreLocal = string.IsNullOrWhiteSpace(customRestoreTargetFolder) ? job.LocalFolderPath : customRestoreTargetFolder;
            Directory.CreateDirectory(restoreLocal);
            sourceSpec = cloudSpec;
            destSpec = restoreLocal;
        }
        else
        {
            if (!Directory.Exists(job.LocalFolderPath))
            {
                throw new DirectoryNotFoundException($"External backup folder '{job.LocalFolderPath}' is not accessible.");
            }
            sourceSpec = job.LocalFolderPath;
            destSpec = cloudSpec;
        }

        var settings = _settingsService.Current;
        _logger.Info("Backup", $"Restoring backup '{job.Name}' non-destructively from '{sourceSpec}' to '{destSpec}'...");

        await _rcloneClient.CopyWithProgressAsync(
            sourceSpec,
            destSpec,
            isSingleFile: false,
            concurrency: settings.MaxConcurrentTransfers,
            bandwidthLimitKbps: settings.GlobalBandwidthLimitKbps,
            tpsLimit: settings.ProviderTpsLimit,
            maxRetries: settings.MaxAutomaticRetries,
            progress: null,
            ct: ct);

        job.LastSummaryMessage = $"Restored non-destructively to '{destSpec}' at {DateTimeOffset.Now:yyyy-MM-dd HH:mm}.";
        await _database.UpsertBackupJobAsync(job, CancellationToken.None);
        _logger.Success("Backup", $"Restored files for backup job '{job.Name}' successfully.");
        BackupsUpdated?.Invoke(this, EventArgs.Empty);
    }

    private async Task SchedulerLoopAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(45));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct)) break;

                var now = DateTimeOffset.UtcNow;
                var jobs = await _database.LoadBackupJobsAsync(ct);
                foreach (var job in jobs)
                {
                    if (!job.IsEnabled || job.Schedule == BackupScheduleKind.ManualOnly) continue;
                    if (job.NextScheduledRunUtc.HasValue && job.NextScheduledRunUtc.Value <= now && job.LastStatus != BackupRunStatus.Running)
                    {
                        try
                        {
                            await RunBackupNowAsync(job.Id, ct);
                        }
                        catch
                        {
                            // Advance schedule so transient error doesn't tight-loop every 45s
                            job.NextScheduledRunUtc = now.AddMinutes(15);
                            await _database.UpsertBackupJobAsync(job, ct);
                        }
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                // Keep scheduler alive
            }
        }
    }

    private static DateTimeOffset? ComputeNextScheduleUtc(BackupScheduleKind schedule, DateTimeOffset fromUtc) => schedule switch
    {
        BackupScheduleKind.Hourly => fromUtc.AddHours(1),
        BackupScheduleKind.Every6Hours => fromUtc.AddHours(6),
        BackupScheduleKind.Daily => fromUtc.AddDays(1),
        BackupScheduleKind.Weekly => fromUtc.AddDays(7),
        _ => null
    };

    public async ValueTask DisposeAsync()
    {
        _schedulerCts.Cancel();
        if (_schedulerTask is not null)
        {
            try { await _schedulerTask; } catch { }
        }
        _schedulerCts.Dispose();
        _runLock.Dispose();
    }
}
