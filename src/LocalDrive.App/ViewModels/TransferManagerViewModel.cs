using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.App.ViewModels;

public sealed class TransferManagerViewModel : ObservableObject
{
    private readonly ITransferManager _transferManager;
    private readonly ISettingsService _settingsService;
    private readonly ToastNotificationService _toasts;

    private string _uploadSpeedText = "0 B/s";
    private string _downloadSpeedText = "0 B/s";
    private bool _isQueuePaused;
    private int _maxConcurrency = 4;
    private int _bandwidthLimitKbps;
    private int _activeCount;
    private int _completedCount;
    private int _failedCount;

    public ObservableCollection<TransferJob> Transfers { get; } = new();
    public bool HasNoTransfers => Transfers.Count == 0;

    public string UploadSpeedText { get => _uploadSpeedText; private set => SetProperty(ref _uploadSpeedText, value); }
    public string DownloadSpeedText { get => _downloadSpeedText; private set => SetProperty(ref _downloadSpeedText, value); }
    public bool IsQueuePaused
    {
        get => _isQueuePaused;
        private set
        {
            if (SetProperty(ref _isQueuePaused, value))
            {
                OnPropertyChanged(nameof(PauseResumeButtonLabel));
            }
        }
    }

    public string PauseResumeButtonLabel => IsQueuePaused ? "Resume All Transfers" : "Pause All Transfers";

    public int MaxConcurrency
    {
        get => _maxConcurrency;
        set => SetProperty(ref _maxConcurrency, Math.Clamp(value, 1, 16));
    }

    public int BandwidthLimitKbps
    {
        get => _bandwidthLimitKbps;
        set => SetProperty(ref _bandwidthLimitKbps, Math.Max(0, value));
    }

    public int ActiveCount { get => _activeCount; private set => SetProperty(ref _activeCount, value); }
    public int CompletedCount { get => _completedCount; private set => SetProperty(ref _completedCount, value); }
    public int FailedCount { get => _failedCount; private set => SetProperty(ref _failedCount, value); }

    public AsyncRelayCommand ToggleQueuePauseCommand { get; }
    public AsyncRelayCommand PauseOrResumeJobCommand { get; }
    public AsyncRelayCommand RetryJobCommand { get; }
    public AsyncRelayCommand CancelJobCommand { get; }
    public AsyncRelayCommand ClearCompletedCommand { get; }
    public AsyncRelayCommand ApplyLimitsCommand { get; }

    public TransferManagerViewModel(
        ITransferManager transferManager,
        ISettingsService settingsService,
        ToastNotificationService toasts)
    {
        _transferManager = transferManager;
        _settingsService = settingsService;
        _toasts = toasts;

        _maxConcurrency = _settingsService.Current.MaxConcurrentTransfers;
        _bandwidthLimitKbps = _settingsService.Current.GlobalBandwidthLimitKbps;

        ToggleQueuePauseCommand = new AsyncRelayCommand(async () =>
        {
            if (_transferManager.IsQueuePaused)
                await _transferManager.ResumeQueueAsync();
            else
                await _transferManager.PauseQueueAsync();
            RefreshList();
        }, onError: ex => _toasts.Error(ex));

        PauseOrResumeJobCommand = new AsyncRelayCommand(async p =>
        {
            if (p is not TransferJob job) return;
            if (job.Status == TransferStatus.Paused)
                await _transferManager.ResumeJobAsync(job.Id);
            else if (job.Status is TransferStatus.InProgress or TransferStatus.Queued)
                await _transferManager.PauseJobAsync(job.Id);
        }, onError: ex => _toasts.Error(ex));

        RetryJobCommand = new AsyncRelayCommand(async p =>
        {
            if (p is TransferJob job)
            {
                await _transferManager.RetryJobAsync(job.Id);
                _toasts.Info("Transfer Retried", $"Re-queued '{job.FileName}'.");
            }
        }, onError: ex => _toasts.Error(ex));

        CancelJobCommand = new AsyncRelayCommand(async p =>
        {
            if (p is TransferJob job)
            {
                await _transferManager.CancelJobAsync(job.Id);
            }
        }, onError: ex => _toasts.Error(ex));

        ClearCompletedCommand = new AsyncRelayCommand(async () =>
        {
            await _transferManager.ClearCompletedHistoryAsync();
            RefreshList();
        }, onError: ex => _toasts.Error(ex));

        ApplyLimitsCommand = new AsyncRelayCommand(async () =>
        {
            await _transferManager.UpdateRuntimeLimitsAsync(MaxConcurrency, BandwidthLimitKbps);
            var bwDesc = BandwidthLimitKbps > 0 ? $"{BandwidthLimitKbps} KB/s" : "Unlimited";
            _toasts.Success("Transfer Limits Updated", $"Concurrency: {MaxConcurrency}, Bandwidth limit: {bwDesc}.");
        }, onError: ex => _toasts.Error(ex));

        Transfers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoTransfers));
        _transferManager.TransfersUpdated += (_, _) => Application.Current?.Dispatcher.InvokeAsync(RefreshList);
    }

    public void RefreshList()
    {
        IsQueuePaused = _transferManager.IsQueuePaused;
        UploadSpeedText = ByteFormatter.FormatSpeed(_transferManager.CurrentUploadSpeedBytesPerSec);
        DownloadSpeedText = ByteFormatter.FormatSpeed(_transferManager.CurrentDownloadSpeedBytesPerSec);

        var all = _transferManager.GetActiveAndRecentJobs();
        ActiveCount = all.Count(j => j.Status is TransferStatus.InProgress or TransferStatus.Queued or TransferStatus.Verifying);
        CompletedCount = all.Count(j => j.Status == TransferStatus.Completed);
        FailedCount = all.Count(j => j.Status == TransferStatus.Failed);

        Transfers.Clear();
        foreach (var j in all)
        {
            Transfers.Add(j);
        }
    }
}
