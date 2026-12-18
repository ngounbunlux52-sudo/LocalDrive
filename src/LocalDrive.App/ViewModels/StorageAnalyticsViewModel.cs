using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.App.ViewModels;

public sealed record FolderSizeRow(string FolderName, long SizeBytes, int FileCount)
{
    public string SizeFormatted => ByteFormatter.FormatBytes(SizeBytes);
}

public sealed class StorageAnalyticsViewModel : ObservableObject
{
    private readonly IAccountService _accountService;
    private readonly ICacheManager _cacheManager;
    private readonly IRcloneClient _rcloneClient;
    private readonly ToastNotificationService _toasts;

    private string _deduplicatedTotalText = "Unavailable";
    private string _deduplicatedUsedText = "Unavailable";
    private string _deduplicatedRemainingText = "Unavailable";
    private double _deduplicatedUsagePercent;
    private string _deduplicationNote = string.Empty;
    private CloudAccount? _selectedAnalysisAccount;
    private bool _isAnalyzingFolders;

    public ObservableCollection<CloudAccount> AccountQuotas { get; } = new();
    public ObservableCollection<PhysicalDiskSummary> PhysicalDisks { get; } = new();
    public ObservableCollection<FolderSizeRow> TopCloudFolders { get; } = new();

    public bool HasNoAccounts => AccountQuotas.Count == 0;
    public bool HasNoTopFolders => TopCloudFolders.Count == 0;

    public string DeduplicatedTotalText { get => _deduplicatedTotalText; private set => SetProperty(ref _deduplicatedTotalText, value); }
    public string DeduplicatedUsedText { get => _deduplicatedUsedText; private set => SetProperty(ref _deduplicatedUsedText, value); }
    public string DeduplicatedRemainingText { get => _deduplicatedRemainingText; private set => SetProperty(ref _deduplicatedRemainingText, value); }
    public double DeduplicatedUsagePercent { get => _deduplicatedUsagePercent; private set => SetProperty(ref _deduplicatedUsagePercent, value); }
    public string DeduplicationNote { get => _deduplicationNote; private set => SetProperty(ref _deduplicationNote, value); }

    public CloudAccount? SelectedAnalysisAccount
    {
        get => _selectedAnalysisAccount;
        set => SetProperty(ref _selectedAnalysisAccount, value);
    }

    public bool IsAnalyzingFolders
    {
        get => _isAnalyzingFolders;
        private set => SetProperty(ref _isAnalyzingFolders, value);
    }

    public AsyncRelayCommand RefreshQuotasCommand { get; }
    public AsyncRelayCommand AnalyzeTopFoldersCommand { get; }

    public StorageAnalyticsViewModel(
        IAccountService accountService,
        ICacheManager cacheManager,
        IRcloneClient rcloneClient,
        ToastNotificationService toasts)
    {
        _accountService = accountService;
        _cacheManager = cacheManager;
        _rcloneClient = rcloneClient;
        _toasts = toasts;

        RefreshQuotasCommand = new AsyncRelayCommand(async () =>
        {
            await _accountService.RefreshAllQuotasAsync();
            await LoadAnalyticsAsync();
            _toasts.Info("Storage Analytics Refreshed", "Updated cloud provider capacities and local physical disk statistics.");
        }, onError: ex => _toasts.Error(ex));

        AnalyzeTopFoldersCommand = new AsyncRelayCommand(AnalyzeCloudFoldersAsync, onError: ex => _toasts.Error(ex));

        AccountQuotas.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoAccounts));
        TopCloudFolders.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoTopFolders));
        _accountService.AccountsChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            try { await LoadAnalyticsAsync(); } catch (Exception ex) { _toasts.Error(ex); }
        });
    }

    public async Task LoadAnalyticsAsync()
    {
        var accounts = await _accountService.GetAccountsAsync();
        var summary = AggregatedQuotaSummary.Aggregate(accounts);

        DeduplicatedTotalText = summary.TotalFormatted;
        DeduplicatedUsedText = summary.UsedFormatted;
        DeduplicatedRemainingText = summary.RemainingFormatted;
        DeduplicatedUsagePercent = summary.UsagePercent;
        DeduplicationNote = summary.DeduplicatedSharedAccounts > 0
            ? $"Shared quota pools deduplicated ({summary.DeduplicatedSharedAccounts} duplicate mount pool(s) excluded from total)."
            : "Cloud capacities retrieved directly via Rclone `about` and separated from local physical SSD capacities.";

        var prevId = SelectedAnalysisAccount?.Id;
        AccountQuotas.Clear();
        foreach (var a in accounts)
        {
            AccountQuotas.Add(a);
        }
        SelectedAnalysisAccount = AccountQuotas.FirstOrDefault(a => a.Id == prevId) ?? AccountQuotas.FirstOrDefault();

        PhysicalDisks.Clear();
        foreach (var d in _cacheManager.GetAvailablePhysicalDisks())
        {
            PhysicalDisks.Add(d);
        }
    }

    private async Task AnalyzeCloudFoldersAsync()
    {
        if (SelectedAnalysisAccount is null)
        {
            _toasts.Info("No Account Selected", "Connect and select a cloud account before analyzing top-level folders.");
            return;
        }
        IsAnalyzingFolders = true;
        try
        {
            var allItems = await _rcloneClient.ListDirectoryAsync(SelectedAnalysisAccount.BuildRemotePath(), recursive: true);
            var grouped = allItems
                .Where(i => !i.IsDirectory)
                .GroupBy(i =>
                {
                    var norm = i.RelativePath.Replace('\\', '/').Trim('/');
                    var slash = norm.IndexOf('/');
                    return slash > 0 ? "/" + norm[..slash] : "/ (Root Files)";
                }, StringComparer.OrdinalIgnoreCase)
                .Select(g => new FolderSizeRow(g.Key, g.Sum(f => f.SizeBytes), g.Count()))
                .OrderByDescending(r => r.SizeBytes)
                .Take(15)
                .ToList();

            TopCloudFolders.Clear();
            foreach (var row in grouped)
            {
                TopCloudFolders.Add(row);
            }

            if (grouped.Count == 0)
            {
                _toasts.Info("No Files Found", $"'{SelectedAnalysisAccount.DisplayName}' currently has no files to analyze.");
            }
        }
        finally
        {
            IsAnalyzingFolders = false;
        }
    }
}
