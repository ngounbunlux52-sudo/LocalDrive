using System.Collections.ObjectModel;
using System.IO;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class CacheManagementViewModel : ObservableObject
{
    private readonly ICacheManager _cacheManager;
    private readonly IMountManager _mountManager;
    private readonly ISettingsService _settingsService;
    private readonly ModernDialogService _dialogs;
    private readonly ToastNotificationService _toasts;

    private string _cacheFolderPath = string.Empty;
    private double _targetCacheSizeGb = 2.0;
    private double _minFreeSpaceProtectionGb = 10.0;
    private string _currentVfsCacheSizeText = "0 B";
    private string _evictableCleanSizeText = "0 B";
    private string _protectedDirtySizeText = "0 B";
    private string _offlinePinnedSizeText = "0 B";
    private string _physicalDiskSummaryText = "—";
    private int _totalCachedFilesCount;
    private int _dirtyUploadFilesCount;
    private bool _hasDiskAlert;
    private bool _isCriticalDiskAlert;
    private string _diskAlertMessage = string.Empty;

    public ObservableCollection<PhysicalDiskSummary> EligiblePhysicalDisks { get; } = new();
    public ObservableCollection<OfflinePinnedItem> OfflinePinnedItems { get; } = new();
    public bool HasNoOfflinePinnedItems => OfflinePinnedItems.Count == 0;

    public string CacheFolderPath { get => _cacheFolderPath; set => SetProperty(ref _cacheFolderPath, value); }
    public double TargetCacheSizeGb { get => _targetCacheSizeGb; set => SetProperty(ref _targetCacheSizeGb, Math.Clamp(value, 0.25, 2048)); }
    public double MinFreeSpaceProtectionGb { get => _minFreeSpaceProtectionGb; set => SetProperty(ref _minFreeSpaceProtectionGb, Math.Clamp(value, 0.25, 2048)); }

    public string CurrentVfsCacheSizeText { get => _currentVfsCacheSizeText; private set => SetProperty(ref _currentVfsCacheSizeText, value); }
    public string EvictableCleanSizeText { get => _evictableCleanSizeText; private set => SetProperty(ref _evictableCleanSizeText, value); }
    public string ProtectedDirtySizeText { get => _protectedDirtySizeText; private set => SetProperty(ref _protectedDirtySizeText, value); }
    public string OfflinePinnedSizeText { get => _offlinePinnedSizeText; private set => SetProperty(ref _offlinePinnedSizeText, value); }
    public string PhysicalDiskSummaryText { get => _physicalDiskSummaryText; private set => SetProperty(ref _physicalDiskSummaryText, value); }
    public int TotalCachedFilesCount { get => _totalCachedFilesCount; private set => SetProperty(ref _totalCachedFilesCount, value); }
    public int DirtyUploadFilesCount { get => _dirtyUploadFilesCount; private set => SetProperty(ref _dirtyUploadFilesCount, value); }
    public bool HasDiskAlert { get => _hasDiskAlert; private set => SetProperty(ref _hasDiskAlert, value); }
    public bool IsCriticalDiskAlert { get => _isCriticalDiskAlert; private set => SetProperty(ref _isCriticalDiskAlert, value); }
    public string DiskAlertMessage { get => _diskAlertMessage; private set => SetProperty(ref _diskAlertMessage, value); }

    public RelayCommand SetPresetTargetGbCommand { get; }
    public RelayCommand BrowseCacheFolderCommand { get; }
    public RelayCommand MoveCacheToPhysicalDiskCommand { get; }
    public AsyncRelayCommand SaveCacheSettingsCommand { get; }
    public AsyncRelayCommand RefreshCacheStatsCommand { get; }
    public AsyncRelayCommand SafeManualCleanupCommand { get; }
    public AsyncRelayCommand RefreshOfflinePinsCommand { get; }
    public AsyncRelayCommand UnpinOfflineFileCommand { get; }

    public CacheManagementViewModel(
        ICacheManager cacheManager,
        IMountManager mountManager,
        ISettingsService settingsService,
        ModernDialogService dialogs,
        ToastNotificationService toasts)
    {
        _cacheManager = cacheManager;
        _mountManager = mountManager;
        _settingsService = settingsService;
        _dialogs = dialogs;
        _toasts = toasts;

        SetPresetTargetGbCommand = new RelayCommand(p =>
        {
            if (p is string s && double.TryParse(s, System.Globalization.CultureInfo.InvariantCulture, out var gb))
            {
                TargetCacheSizeGb = gb;
            }
        });

        BrowseCacheFolderCommand = new RelayCommand(() =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = "Select Physical Disk Folder for VFS Streaming Cache (Never Select a Virtual Cloud Drive)"
            };
            if (dlg.ShowDialog() == true)
            {
                CacheFolderPath = dlg.FolderName;
            }
        });

        MoveCacheToPhysicalDiskCommand = new RelayCommand(p =>
        {
            if (p is PhysicalDiskSummary disk)
            {
                CacheFolderPath = Path.Combine(disk.RootPath, "LocalDriveCache", "vfs_root");
            }
        });

        SaveCacheSettingsCommand = new AsyncRelayCommand(SaveSettingsAsync, onError: ex => _toasts.Error(ex));
        RefreshCacheStatsCommand = new AsyncRelayCommand(LoadCacheStateAsync, onError: ex => _toasts.Error(ex));
        SafeManualCleanupCommand = new AsyncRelayCommand(ExecuteSafeCleanupAsync, onError: ex => _toasts.Error(ex));
        RefreshOfflinePinsCommand = new AsyncRelayCommand(async () =>
        {
            await _cacheManager.RefreshOfflinePinnedItemsAsync();
            await LoadCacheStateAsync();
            _toasts.Success("Offline Copies Synced", "Refreshed managed offline copies from cloud storage.");
        }, onError: ex => _toasts.Error(ex));

        UnpinOfflineFileCommand = new AsyncRelayCommand(async p =>
        {
            if (p is not OfflinePinnedItem pin) return;
            await _cacheManager.UnpinOfflineFileAsync(pin.Id, deleteLocalOfflineCopy: true);
            await LoadCacheStateAsync();
            _toasts.Info("Unpinned", $"Removed local offline copy for '{pin.RemoteRelativePath}'. Remote cloud file remains safe.");
        }, onError: ex => _toasts.Error(ex));

        OfflinePinnedItems.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoOfflinePinnedItems));
    }

    public async Task LoadCacheStateAsync()
    {
        var settings = _settingsService.Current;
        CacheFolderPath = settings.GlobalCacheDirectory;
        TargetCacheSizeGb = Math.Round(settings.DefaultCacheSizeTargetBytes / (1024.0 * 1024 * 1024), 2);
        MinFreeSpaceProtectionGb = Math.Round(settings.DefaultMinFreeSpaceBytes / (1024.0 * 1024 * 1024), 2);

        EligiblePhysicalDisks.Clear();
        foreach (var disk in _cacheManager.GetAvailablePhysicalDisks())
        {
            EligiblePhysicalDisks.Add(disk);
        }

        var stats = await _cacheManager.InspectCacheAsync();
        CurrentVfsCacheSizeText = ByteFormatter.FormatBytes(stats.VfsCacheBytesOnDisk);
        EvictableCleanSizeText = ByteFormatter.FormatBytes(stats.EvictableCleanBytes);
        ProtectedDirtySizeText = ByteFormatter.FormatBytes(stats.ProtectedDirtyUploadBytes);
        OfflinePinnedSizeText = ByteFormatter.FormatBytes(stats.OfflinePinnedCopiesBytes);
        TotalCachedFilesCount = stats.TotalCachedFiles;
        DirtyUploadFilesCount = stats.DirtyPendingUploadFiles;
        PhysicalDiskSummaryText = $"{stats.PhysicalDriveRoot} — {ByteFormatter.FormatBytes(stats.PhysicalDriveFreeBytes)} free of {ByteFormatter.FormatBytes(stats.PhysicalDriveTotalBytes)}";
        HasDiskAlert = stats.IsLowDiskSpaceWarning;
        IsCriticalDiskAlert = stats.IsCriticalDiskSpaceAlert;
        DiskAlertMessage = stats.AlertMessage ?? string.Empty;

        var pins = await _cacheManager.GetOfflinePinnedItemsAsync();
        OfflinePinnedItems.Clear();
        foreach (var pin in pins)
        {
            OfflinePinnedItems.Add(pin);
        }
    }

    private async Task SaveSettingsAsync()
    {
        var configs = await _mountManager.GetConfigurationsAsync();
        var virtualLetters = configs.Select(c => c.DriveLetter).ToArray();

        await _cacheManager.ChangeCacheDirectoryAsync(CacheFolderPath, virtualLetters);

        var cur = _settingsService.Current;
        cur.DefaultCacheSizeTargetBytes = (long)(TargetCacheSizeGb * 1024 * 1024 * 1024);
        cur.DefaultMinFreeSpaceBytes = (long)(MinFreeSpaceProtectionGb * 1024 * 1024 * 1024);
        await _settingsService.SaveAsync(cur);

        await LoadCacheStateAsync();
        _toasts.Success("Cache Settings Saved", $"Target: {TargetCacheSizeGb:0.##} GB, Min Free Space Protection: {MinFreeSpaceProtectionGb:0.##} GB.");
    }

    private async Task ExecuteSafeCleanupAsync()
    {
        var confirmed = await _dialogs.ConfirmAsync(
            "Run Safe VFS Cache Cleanup?",
            "LocalDrive will evict clean, unlocked temporary VFS cache files from your local disk.\n\n" +
            "• Dirty cached files and incomplete/pending cloud uploads are strictly protected and will NEVER be deleted.\n" +
            "• Managed Offline Pinned files are kept intact.",
            confirmText: "Clean Eligible Cache",
            cancelText: "Cancel");

        if (!confirmed) return;

        var res = await _cacheManager.CleanupEligibleCacheAsync(0);
        await LoadCacheStateAsync();

        _toasts.Success(
            "Safe Cleanup Complete",
            $"Freed {ByteFormatter.FormatBytes(res.FreedBytes)} ({res.DeletedFilesCount} clean file(s)); protected {res.SkippedDirtyOrLockedCount} active/dirty file(s).");
    }
}
