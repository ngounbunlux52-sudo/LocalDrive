using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.App.ViewModels;

public sealed class DashboardViewModel : ObservableObject
{
    private readonly IAccountService _accountService;
    private readonly IMountManager _mountManager;
    private readonly ITransferManager _transferManager;
    private readonly ICacheManager _cacheManager;
    private readonly IActivityLogger _activityLogger;
    private readonly ToastNotificationService _toasts;
    private readonly Action _navigateAddAccount;
    private readonly Func<Task>? _quickSignInGoogleAsync;

    private string _totalCloudStorage = "Unavailable";
    private string _usedCloudStorage = "Unavailable";
    private string _remainingCloudStorage = "Unavailable";
    private double _cloudUsagePercent;
    private string _quotaFootnote = "Connect a cloud account to retrieve live storage capacity via Rclone.";
    private int _connectedAccountsCount;
    private int _mountedDrivesCount;
    private string _uploadSpeedText = "0 B/s";
    private string _downloadSpeedText = "0 B/s";
    private string _localCacheUsageText = "0 B";
    private string _physicalDiskFreeText = "—";
    private string _cloudConnectionHeadline = "No Accounts Connected";
    private bool _hasLowDiskSpaceAlert;
    private string _lowDiskSpaceAlertText = string.Empty;

    public string TotalCloudStorage { get => _totalCloudStorage; private set => SetProperty(ref _totalCloudStorage, value); }
    public string UsedCloudStorage { get => _usedCloudStorage; private set => SetProperty(ref _usedCloudStorage, value); }
    public string RemainingCloudStorage { get => _remainingCloudStorage; private set => SetProperty(ref _remainingCloudStorage, value); }
    public double CloudUsagePercent { get => _cloudUsagePercent; private set => SetProperty(ref _cloudUsagePercent, value); }
    public string QuotaFootnote { get => _quotaFootnote; private set => SetProperty(ref _quotaFootnote, value); }
    public int ConnectedAccountsCount { get => _connectedAccountsCount; private set => SetProperty(ref _connectedAccountsCount, value); }
    public int MountedDrivesCount { get => _mountedDrivesCount; private set => SetProperty(ref _mountedDrivesCount, value); }
    public string UploadSpeedText { get => _uploadSpeedText; private set => SetProperty(ref _uploadSpeedText, value); }
    public string DownloadSpeedText { get => _downloadSpeedText; private set => SetProperty(ref _downloadSpeedText, value); }
    public string LocalCacheUsageText { get => _localCacheUsageText; private set => SetProperty(ref _localCacheUsageText, value); }
    public string PhysicalDiskFreeText { get => _physicalDiskFreeText; private set => SetProperty(ref _physicalDiskFreeText, value); }
    public string CloudConnectionHeadline { get => _cloudConnectionHeadline; private set => SetProperty(ref _cloudConnectionHeadline, value); }
    public bool HasLowDiskSpaceAlert { get => _hasLowDiskSpaceAlert; private set => SetProperty(ref _hasLowDiskSpaceAlert, value); }
    public string LowDiskSpaceAlertText { get => _lowDiskSpaceAlertText; private set => SetProperty(ref _lowDiskSpaceAlertText, value); }

    public ObservableCollection<MountedDriveState> ActiveDrives { get; } = new();
    public ObservableCollection<TransferJob> ActiveTransfers { get; } = new();
    public ObservableCollection<ActivityLogEntry> RecentActivities { get; } = new();

    public bool HasNoActiveDrives => ActiveDrives.Count == 0;
    public bool HasNoActiveTransfers => ActiveTransfers.Count == 0;
    public bool HasNoRecentActivities => RecentActivities.Count == 0;

    public AsyncRelayCommand RefreshDashboardCommand { get; }
    public AsyncRelayCommand RefreshCloudQuotasCommand { get; }
    public AsyncRelayCommand MountAllCommand { get; }
    public AsyncRelayCommand UnmountAllCommand { get; }
    public RelayCommand OpenAddAccountCommand { get; }
    public AsyncRelayCommand QuickSignInGoogleCommand { get; }

    public DashboardViewModel(
        IAccountService accountService,
        IMountManager mountManager,
        ITransferManager transferManager,
        ICacheManager cacheManager,
        IActivityLogger activityLogger,
        ToastNotificationService toasts,
        Action navigateAddAccount,
        Func<Task>? quickSignInGoogleAsync = null)
    {
        _accountService = accountService;
        _mountManager = mountManager;
        _transferManager = transferManager;
        _cacheManager = cacheManager;
        _activityLogger = activityLogger;
        _toasts = toasts;
        _navigateAddAccount = navigateAddAccount;
        _quickSignInGoogleAsync = quickSignInGoogleAsync;

        RefreshDashboardCommand = new AsyncRelayCommand(RefreshSnapshotAsync, onError: ex => _toasts.Error(ex));
        RefreshCloudQuotasCommand = new AsyncRelayCommand(async () =>
        {
            await _accountService.RefreshAllQuotasAsync();
            await RefreshSnapshotAsync();
            _toasts.Info("Quotas Updated", "Refreshed live cloud capacity from connected providers.");
        }, onError: ex => _toasts.Error(ex));
        MountAllCommand = new AsyncRelayCommand(async () =>
        {
            await _mountManager.MountAllConfiguredAsync(false);
            await RefreshSnapshotAsync();
        }, onError: ex => _toasts.Error(ex));
        UnmountAllCommand = new AsyncRelayCommand(async () =>
        {
            await _mountManager.UnmountAllAsync(true);
            await RefreshSnapshotAsync();
        }, onError: ex => _toasts.Error(ex));
        OpenAddAccountCommand = new RelayCommand(_navigateAddAccount);
        QuickSignInGoogleCommand = new AsyncRelayCommand(async () =>
        {
            if (_quickSignInGoogleAsync is not null)
            {
                await _quickSignInGoogleAsync();
            }
            else
            {
                _navigateAddAccount();
            }
        }, onError: ex => _toasts.Error(ex));

        ActiveDrives.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoActiveDrives));
        ActiveTransfers.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoActiveTransfers));
        RecentActivities.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoRecentActivities));

        _accountService.AccountsChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            try { await RefreshSnapshotAsync(); } catch (Exception ex) { _toasts.Error(ex); }
        });
        _mountManager.MountStatesChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(UpdateLiveTelemetryOnly);
        _transferManager.TransfersUpdated += (_, _) => Application.Current?.Dispatcher.InvokeAsync(UpdateLiveTelemetryOnly);
        _activityLogger.EntryAdded += (_, entry) => Application.Current?.Dispatcher.InvokeAsync(() =>
        {
            RecentActivities.Insert(0, entry);
            while (RecentActivities.Count > 12)
            {
                RecentActivities.RemoveAt(RecentActivities.Count - 1);
            }
        });
    }

    public async Task RefreshSnapshotAsync()
    {
        var accounts = await _accountService.GetAccountsAsync();
        var summary = AggregatedQuotaSummary.Aggregate(accounts);
        var cacheStats = await _cacheManager.InspectCacheAsync();
        var logs = await _activityLogger.GetRecentEntriesAsync(12);

        ConnectedAccountsCount = accounts.Count;
        TotalCloudStorage = summary.TotalFormatted;
        UsedCloudStorage = summary.UsedFormatted;
        RemainingCloudStorage = summary.RemainingFormatted;
        CloudUsagePercent = summary.UsagePercent;

        if (accounts.Count == 0)
        {
            QuotaFootnote = "No cloud accounts connected yet. Click 'Add Cloud Account' to sign in via browser OAuth 2.0.";
            CloudConnectionHeadline = "No Accounts Connected";
        }
        else if (!summary.HasAnyQuotaData)
        {
            QuotaFootnote = "Connected provider(s) do not expose storage quota capacities (shown as Unavailable).";
            CloudConnectionHeadline = $"{accounts.Count(a => a.ConnectionStatus == AccountConnectionStatus.Connected)}/{accounts.Count} Online";
        }
        else
        {
            var dedupNote = summary.DeduplicatedSharedAccounts > 0
                ? $" ({summary.DeduplicatedSharedAccounts} shared-quota mount(s) deduplicated to prevent double counting)."
                : " (Cloud capacity is completely separate from local physical SSD storage).";
            QuotaFootnote = $"Reporting live capacity from {summary.AccountsReportingQuota} account(s){dedupNote}";
            int healthy = accounts.Count(a => a.ConnectionStatus == AccountConnectionStatus.Connected);
            CloudConnectionHeadline = healthy == accounts.Count ? "All Accounts Healthy" : $"{healthy}/{accounts.Count} Accounts Healthy";
        }

        LocalCacheUsageText = ByteFormatter.FormatBytes(cacheStats.TotalLocalFootprintBytes);
        PhysicalDiskFreeText = $"{ByteFormatter.FormatBytes(cacheStats.PhysicalDriveFreeBytes)} free on physical disk {cacheStats.PhysicalDriveRoot}";
        HasLowDiskSpaceAlert = cacheStats.IsLowDiskSpaceWarning;
        LowDiskSpaceAlertText = cacheStats.AlertMessage ?? string.Empty;

        RecentActivities.Clear();
        foreach (var log in logs)
        {
            RecentActivities.Add(log);
        }

        UpdateLiveTelemetryOnly();
    }

    private void UpdateLiveTelemetryOnly()
    {
        var states = _mountManager.GetActiveStates();
        var mounted = states.Where(s => s.Status == MountStatus.Mounted).ToList();
        MountedDrivesCount = mounted.Count;

        double up = _transferManager.CurrentUploadSpeedBytesPerSec + mounted.Sum(s => s.UploadSpeedBytesPerSec);
        double down = _transferManager.CurrentDownloadSpeedBytesPerSec + mounted.Sum(s => s.DownloadSpeedBytesPerSec);
        UploadSpeedText = ByteFormatter.FormatSpeed(up);
        DownloadSpeedText = ByteFormatter.FormatSpeed(down);

        ActiveDrives.Clear();
        foreach (var st in states)
        {
            ActiveDrives.Add(st);
        }

        ActiveTransfers.Clear();
        foreach (var tr in _transferManager.GetActiveAndRecentJobs()
                     .Where(j => j.Status is TransferStatus.InProgress or TransferStatus.Queued or TransferStatus.Verifying)
                     .Take(8))
        {
            ActiveTransfers.Add(tr);
        }
    }
}
