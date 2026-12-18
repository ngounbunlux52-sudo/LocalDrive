using System.Collections.Concurrent;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Transfers;

public sealed class TransferManager : ITransferManager
{
    private readonly LocalDriveDatabase _database;
    private readonly IRcloneClient _rcloneClient;
    private readonly ISettingsService _settingsService;
    private readonly IActivityLogger _logger;

    private readonly ConcurrentDictionary<string, TransferJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _runningJobCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pausingJobIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _dispatcherSignal = new(0);
    private readonly CancellationTokenSource _shutdownCts = new();
    private readonly Task _dispatcherTask;

    private volatile bool _isQueuePaused;
    private int _activeWorkersCount;

    public event EventHandler? TransfersUpdated;

    public bool IsQueuePaused => _isQueuePaused;

    public double CurrentUploadSpeedBytesPerSec =>
        _jobs.Values
            .Where(j => j.Status == TransferStatus.InProgress &&
                        j.Direction is TransferDirection.Upload or TransferDirection.BackupCopy or TransferDirection.CloudToCloudCopy or TransferDirection.CloudToCloudVerifiedMove)
            .Sum(j => j.SpeedBytesPerSec);

    public double CurrentDownloadSpeedBytesPerSec =>
        _jobs.Values
            .Where(j => j.Status == TransferStatus.InProgress &&
                        j.Direction is TransferDirection.Download or TransferDirection.OfflinePinSync or TransferDirection.BackupRestore)
            .Sum(j => j.SpeedBytesPerSec);

    public TransferManager(
        LocalDriveDatabase database,
        IRcloneClient rcloneClient,
        ISettingsService settingsService,
        IActivityLogger logger)
    {
        _database = database;
        _rcloneClient = rcloneClient;
        _settingsService = settingsService;
        _logger = logger;

        _dispatcherTask = Task.Run(() => DispatcherLoopAsync(_shutdownCts.Token));
    }

    public IReadOnlyList<TransferJob> GetActiveAndRecentJobs() =>
        _jobs.Values
            .OrderByDescending(j => j.Status is TransferStatus.InProgress or TransferStatus.Verifying)
            .ThenByDescending(j => j.Status == TransferStatus.Queued)
            .ThenByDescending(j => j.CreatedUtc)
            .ToArray();

    public async Task InitializeAndRecoverIncompleteJobsAsync(CancellationToken ct = default)
    {
        var persisted = await _database.LoadTransferJobsAsync(300, ct);
        int recoveredCount = 0;

        foreach (var job in persisted)
        {
            if (job.Status is TransferStatus.InProgress or TransferStatus.Verifying)
            {
                // Recover interrupted transfers from prior crash or unexpected power loss
                job.Status = TransferStatus.Queued;
                job.SpeedBytesPerSec = 0;
                job.EtaSeconds = null;
                job.ErrorMessage = "Recovered after previous session interruption — queued to resume.";
                await _database.UpsertTransferJobAsync(job, ct);
                recoveredCount++;
            }
            _jobs[job.Id] = job;
        }

        if (recoveredCount > 0)
        {
            _logger.Info("Transfers", $"Recovered {recoveredCount} interrupted transfer(s) from previous session.");
        }

        TransfersUpdated?.Invoke(this, EventArgs.Empty);
        SignalDispatcher();
    }

    public async Task<TransferJob> EnqueueJobAsync(TransferJob job, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(job);
        job.Status = _isQueuePaused ? TransferStatus.Paused : TransferStatus.Queued;
        _jobs[job.Id] = job;
        await _database.UpsertTransferJobAsync(job, ct);
        TransfersUpdated?.Invoke(this, EventArgs.Empty);
        SignalDispatcher();
        return job;
    }

    public async Task PauseQueueAsync()
    {
        _isQueuePaused = true;
        foreach (var job in _jobs.Values.Where(j => j.Status is TransferStatus.InProgress or TransferStatus.Queued))
        {
            await PauseJobAsync(job.Id);
        }
        _logger.Info("Transfers", "Paused active transfer queue.");
        TransfersUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task ResumeQueueAsync()
    {
        _isQueuePaused = false;
        foreach (var job in _jobs.Values.Where(j => j.Status == TransferStatus.Paused))
        {
            job.Status = TransferStatus.Queued;
            job.ErrorMessage = null;
            await _database.UpsertTransferJobAsync(job);
        }
        _logger.Info("Transfers", "Resumed transfer queue.");
        TransfersUpdated?.Invoke(this, EventArgs.Empty);
        SignalDispatcher();
    }

    public async Task PauseJobAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return;

        lock (_pausingJobIds)
        {
            _pausingJobIds.Add(jobId);
        }

        if (_runningJobCts.TryGetValue(jobId, out var cts))
        {
            cts.Cancel();
        }
        else if (job.Status == TransferStatus.Queued)
        {
            job.Status = TransferStatus.Paused;
            job.SpeedBytesPerSec = 0;
            job.EtaSeconds = null;
            await _database.UpsertTransferJobAsync(job);
            lock (_pausingJobIds)
            {
                _pausingJobIds.Remove(jobId);
            }
        }

        TransfersUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task ResumeJobAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return;
        if (job.Status != TransferStatus.Paused) return;

        job.Status = TransferStatus.Queued;
        job.ErrorMessage = null;
        await _database.UpsertTransferJobAsync(job);
        TransfersUpdated?.Invoke(this, EventArgs.Empty);
        SignalDispatcher();
    }

    public async Task CancelJobAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return;

        lock (_pausingJobIds)
        {
            _pausingJobIds.Remove(jobId);
        }

        if (_runningJobCts.TryGetValue(jobId, out var cts))
        {
            cts.Cancel();
        }
        else
        {
            job.Status = TransferStatus.Canceled;
            job.SpeedBytesPerSec = 0;
            job.EtaSeconds = null;
            job.CompletedUtc = DateTimeOffset.UtcNow;
            await _database.UpsertTransferJobAsync(job);
        }

        TransfersUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task RetryJobAsync(string jobId)
    {
        if (!_jobs.TryGetValue(jobId, out var job)) return;
        if (job.Status is not (TransferStatus.Failed or TransferStatus.Canceled)) return;

        job.Status = TransferStatus.Queued;
        job.ErrorMessage = null;
        job.CompletedUtc = null;
        job.SpeedBytesPerSec = 0;
        job.EtaSeconds = null;
        await _database.UpsertTransferJobAsync(job);
        TransfersUpdated?.Invoke(this, EventArgs.Empty);
        SignalDispatcher();
    }

    public async Task ClearCompletedHistoryAsync(CancellationToken ct = default)
    {
        foreach (var kv in _jobs.ToArray())
        {
            if (kv.Value.Status is TransferStatus.Completed or TransferStatus.Canceled)
            {
                _jobs.TryRemove(kv.Key, out _);
            }
        }
        await _database.DeleteCompletedTransfersAsync(ct);
        TransfersUpdated?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateRuntimeLimitsAsync(int maxConcurrency, int bandwidthLimitKbps, CancellationToken ct = default)
    {
        var current = _settingsService.Current;
        current.MaxConcurrentTransfers = Math.Clamp(maxConcurrency, 1, 16);
        current.GlobalBandwidthLimitKbps = Math.Max(0, bandwidthLimitKbps);
        await _settingsService.SaveAsync(current, ct);
        SignalDispatcher();
    }

    private void SignalDispatcher()
    {
        try
        {
            _dispatcherSignal.Release();
        }
        catch
        {
            // Ignore during disposal
        }
    }

    private async Task DispatcherLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await _dispatcherSignal.WaitAsync(TimeSpan.FromSeconds(1), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (_isQueuePaused)
            {
                continue;
            }

            int maxWorkers = Math.Clamp(_settingsService.Current.MaxConcurrentTransfers, 1, 16);
            while (Volatile.Read(ref _activeWorkersCount) < maxWorkers && !_isQueuePaused)
            {
                var nextJob = _jobs.Values
                    .Where(j => j.Status == TransferStatus.Queued && !_runningJobCts.ContainsKey(j.Id))
                    .OrderBy(j => j.CreatedUtc)
                    .FirstOrDefault();

                if (nextJob is null)
                {
                    break;
                }

                var jobCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (!_runningJobCts.TryAdd(nextJob.Id, jobCts))
                {
                    jobCts.Dispose();
                    continue;
                }

                nextJob.Status = TransferStatus.InProgress;
                Interlocked.Increment(ref _activeWorkersCount);
                TransfersUpdated?.Invoke(this, EventArgs.Empty);

                _ = Task.Run(() => ExecuteJobWithBackoffAsync(nextJob, jobCts, ct), ct);
            }
        }
    }

    private async Task ExecuteJobWithBackoffAsync(TransferJob job, CancellationTokenSource jobCts, CancellationToken appCt)
    {
        var settings = _settingsService.Current;
        int maxAttempts = Math.Clamp(settings.MaxAutomaticRetries, 1, 10);
        DateTimeOffset lastUiNotify = DateTimeOffset.MinValue;

        try
        {
            await _database.UpsertTransferJobAsync(job, CancellationToken.None);

            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                job.AttemptCount = attempt;
                job.Status = TransferStatus.InProgress;
                TransfersUpdated?.Invoke(this, EventArgs.Empty);

                var progress = new Progress<RcloneProgressSnapshot>(snap =>
                {
                    job.TransferredBytes = snap.TransferredBytes;
                    if (snap.TotalBytes > 0)
                    {
                        job.TotalBytes = snap.TotalBytes;
                    }
                    job.SpeedBytesPerSec = snap.SpeedBytesPerSec;
                    job.EtaSeconds = snap.EtaSeconds;

                    var now = DateTimeOffset.UtcNow;
                    if ((now - lastUiNotify).TotalMilliseconds >= 300)
                    {
                        lastUiNotify = now;
                        TransfersUpdated?.Invoke(this, EventArgs.Empty);
                    }
                });

                try
                {
                    bool isSingleFile = job.TotalBytes >= 0 && !job.FileName.EndsWith('/');
                    await _rcloneClient.CopyWithProgressAsync(
                        job.SourceRcloneSpec,
                        job.DestinationRcloneSpec,
                        isSingleFile: isSingleFile,
                        concurrency: Math.Max(1, settings.MaxConcurrentTransfers / 2),
                        bandwidthLimitKbps: settings.GlobalBandwidthLimitKbps,
                        tpsLimit: settings.ProviderTpsLimit,
                        maxRetries: 2,
                        progress: progress,
                        ct: jobCts.Token);

                    // For cross-account verified moves, strictly verify destination before removing source
                    if (job.DeleteSourceAfterVerification)
                    {
                        job.Status = TransferStatus.Verifying;
                        job.SpeedBytesPerSec = 0;
                        TransfersUpdated?.Invoke(this, EventArgs.Empty);

                        bool verified = await _rcloneClient.VerifyMatchingAsync(
                            job.SourceRcloneSpec,
                            job.DestinationRcloneSpec,
                            isSingleFile: isSingleFile,
                            ct: jobCts.Token);

                        if (!verified)
                        {
                            throw new LocalDriveException(
                                LocalDriveErrorCode.UploadFailed,
                                "Destination Verification Failed",
                                $"Copied '{job.FileName}', but destination verification check did not match the source file. Original source file was kept safe.",
                                "Retry the transfer and check remote storage quota.");
                        }

                        await _rcloneClient.DeleteItemAsync(job.SourceRcloneSpec, isDirectory: !isSingleFile, ct: jobCts.Token);
                    }

                    if (job.TotalBytes > 0)
                    {
                        job.TransferredBytes = job.TotalBytes;
                    }
                    job.SpeedBytesPerSec = 0;
                    job.EtaSeconds = 0;
                    job.Status = TransferStatus.Completed;
                    job.ErrorMessage = null;
                    job.CompletedUtc = DateTimeOffset.UtcNow;

                    await _database.UpsertTransferJobAsync(job, CancellationToken.None);
                    _logger.Success("Transfers", $"Completed {job.Direction}: '{job.FileName}' ({job.SizeFormatted}).");
                    return;
                }
                catch (OperationCanceledException) when (!appCt.IsCancellationRequested)
                {
                    bool wasPause;
                    lock (_pausingJobIds)
                    {
                        wasPause = _pausingJobIds.Remove(job.Id);
                    }

                    job.SpeedBytesPerSec = 0;
                    job.EtaSeconds = null;
                    job.Status = wasPause ? TransferStatus.Paused : TransferStatus.Canceled;
                    if (!wasPause)
                    {
                        job.CompletedUtc = DateTimeOffset.UtcNow;
                    }
                    await _database.UpsertTransferJobAsync(job, CancellationToken.None);
                    return;
                }
                catch (Exception ex) when (!appCt.IsCancellationRequested)
                {
                    var classified = ErrorClassifier.Classify(ex);
                    job.SpeedBytesPerSec = 0;
                    job.EtaSeconds = null;

                    if (classified.IsRetryable && attempt < maxAttempts)
                    {
                        // Exponential backoff with jitter (2s, 4s, 8s, 16s, 30s)
                        var backoffSec = Math.Min(30, (int)Math.Pow(2, attempt)) + Random.Shared.Next(0, 2);
                        job.ErrorMessage = $"{classified.Title} — retrying in {backoffSec}s (attempt {attempt}/{maxAttempts})...";
                        TransfersUpdated?.Invoke(this, EventArgs.Empty);
                        _logger.Warn("Transfers", $"Transient failure on '{job.FileName}' ({classified.Title}); retrying in {backoffSec}s.");
                        try
                        {
                            await Task.Delay(TimeSpan.FromSeconds(backoffSec), jobCts.Token);
                        }
                        catch (OperationCanceledException) when (!appCt.IsCancellationRequested)
                        {
                            bool wasPause;
                            lock (_pausingJobIds)
                            {
                                wasPause = _pausingJobIds.Remove(job.Id);
                            }

                            job.SpeedBytesPerSec = 0;
                            job.EtaSeconds = null;
                            job.Status = wasPause ? TransferStatus.Paused : TransferStatus.Canceled;
                            if (!wasPause)
                            {
                                job.CompletedUtc = DateTimeOffset.UtcNow;
                            }
                            await _database.UpsertTransferJobAsync(job, CancellationToken.None);
                            return;
                        }
                        continue;
                    }

                    job.Status = TransferStatus.Failed;
                    job.ErrorMessage = $"{classified.Title}: {classified.Explanation}";
                    job.CompletedUtc = DateTimeOffset.UtcNow;
                    await _database.UpsertTransferJobAsync(job, CancellationToken.None);
                    _logger.Error("Transfers", $"Transfer failed for '{job.FileName}': {job.ErrorMessage}");
                    return;
                }
            }
        }
        finally
        {
            if (_runningJobCts.TryRemove(job.Id, out var removedCts))
            {
                removedCts.Dispose();
            }
            Interlocked.Decrement(ref _activeWorkersCount);
            TransfersUpdated?.Invoke(this, EventArgs.Empty);
            SignalDispatcher();
        }
    }

    public async ValueTask DisposeAsync()
    {
        _shutdownCts.Cancel();
        foreach (var cts in _runningJobCts.Values)
        {
            try { cts.Cancel(); } catch { }
        }
        try
        {
            await _dispatcherTask;
        }
        catch
        {
            // Ignore shutdown cancellation
        }
        _shutdownCts.Dispose();
        _dispatcherSignal.Dispose();
    }
}
