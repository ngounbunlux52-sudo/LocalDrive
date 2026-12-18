using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class FileManagerViewModel : ObservableObject
{
    private readonly IAccountService _accountService;
    private readonly IMountManager _mountManager;
    private readonly IFileManagerService _fileManagerService;
    private readonly ICacheManager _cacheManager;
    private readonly ModernDialogService _dialogs;
    private readonly ToastNotificationService _toasts;

    private CloudAccount? _selectedAccount;
    private CloudAccount? _targetTransferAccount;
    private string _targetTransferFolder = string.Empty;
    private string _currentRelativePath = string.Empty;
    private string _searchQuery = string.Empty;
    private CloudFileItem? _selectedItem;
    private bool _isLoading;
    private string _statusText = "Select a connected cloud account to browse folders on demand.";

    public ObservableCollection<CloudAccount> Accounts { get; } = new();
    public ObservableCollection<CloudFileItem> Items { get; } = new();

    public CloudAccount? SelectedAccount
    {
        get => _selectedAccount;
        set
        {
            var prevId = _selectedAccount?.Id;
            if (SetProperty(ref _selectedAccount, value))
            {
                if (!string.Equals(prevId, value?.Id, StringComparison.OrdinalIgnoreCase))
                {
                    _currentRelativePath = string.Empty;
                    OnPropertyChanged(nameof(CurrentPathDisplay));
                }
                OnPropertyChanged(nameof(HasSelectedAccount));
                _ = BrowseCurrentFolderSafeAsync();
            }
        }
    }

    public bool HasSelectedAccount => SelectedAccount is not null;
    public bool HasNoItems => Items.Count == 0;

    public CloudAccount? TargetTransferAccount
    {
        get => _targetTransferAccount;
        set => SetProperty(ref _targetTransferAccount, value);
    }

    public string TargetTransferFolder
    {
        get => _targetTransferFolder;
        set => SetProperty(ref _targetTransferFolder, value);
    }

    public string CurrentRelativePath
    {
        get => _currentRelativePath;
        set
        {
            if (SetProperty(ref _currentRelativePath, value))
            {
                OnPropertyChanged(nameof(CurrentPathDisplay));
            }
        }
    }

    public string CurrentPathDisplay => string.IsNullOrWhiteSpace(CurrentRelativePath) ? "/" : "/" + CurrentRelativePath.Trim('/');

    public string SearchQuery
    {
        get => _searchQuery;
        set => SetProperty(ref _searchQuery, value);
    }

    public CloudFileItem? SelectedItem
    {
        get => _selectedItem;
        set => SetProperty(ref _selectedItem, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        private set => SetProperty(ref _isLoading, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand NavigateUpCommand { get; }
    public AsyncRelayCommand OpenOrEnterItemCommand { get; }
    public AsyncRelayCommand SearchCommand { get; }
    public AsyncRelayCommand NewFolderCommand { get; }
    public AsyncRelayCommand UploadFilesDialogCommand { get; }
    public AsyncRelayCommand DownloadSelectedCommand { get; }
    public AsyncRelayCommand RenameSelectedCommand { get; }
    public AsyncRelayCommand DeleteSelectedCommand { get; }
    public AsyncRelayCommand CopyToOtherAccountCommand { get; }
    public AsyncRelayCommand VerifiedMoveToOtherAccountCommand { get; }
    public AsyncRelayCommand PinOfflineCommand { get; }
    public AsyncRelayCommand ShowPropertiesCommand { get; }
    public RelayCommand OpenMountedExplorerCommand { get; }

    public FileManagerViewModel(
        IAccountService accountService,
        IMountManager mountManager,
        IFileManagerService fileManagerService,
        ICacheManager cacheManager,
        ModernDialogService dialogs,
        ToastNotificationService toasts)
    {
        _accountService = accountService;
        _mountManager = mountManager;
        _fileManagerService = fileManagerService;
        _cacheManager = cacheManager;
        _dialogs = dialogs;
        _toasts = toasts;

        RefreshCommand = new AsyncRelayCommand(BrowseCurrentFolderAsync, onError: ex => _toasts.Error(ex));
        NavigateUpCommand = new AsyncRelayCommand(NavigateUpAsync, onError: ex => _toasts.Error(ex));
        OpenOrEnterItemCommand = new AsyncRelayCommand(p => OpenOrEnterAsync((p as CloudFileItem) ?? SelectedItem), onError: ex => _toasts.Error(ex));
        SearchCommand = new AsyncRelayCommand(ExecuteSearchAsync, onError: ex => _toasts.Error(ex));
        NewFolderCommand = new AsyncRelayCommand(CreateNewFolderAsync, onError: ex => _toasts.Error(ex));
        UploadFilesDialogCommand = new AsyncRelayCommand(UploadWithDialogAsync, onError: ex => _toasts.Error(ex));
        DownloadSelectedCommand = new AsyncRelayCommand(DownloadSelectedAsync, onError: ex => _toasts.Error(ex));
        RenameSelectedCommand = new AsyncRelayCommand(RenameSelectedAsync, onError: ex => _toasts.Error(ex));
        DeleteSelectedCommand = new AsyncRelayCommand(DeleteSelectedAsync, onError: ex => _toasts.Error(ex));
        CopyToOtherAccountCommand = new AsyncRelayCommand(() => TransferToAnotherAccountAsync(moveAfterVerify: false), onError: ex => _toasts.Error(ex));
        VerifiedMoveToOtherAccountCommand = new AsyncRelayCommand(() => TransferToAnotherAccountAsync(moveAfterVerify: true), onError: ex => _toasts.Error(ex));
        PinOfflineCommand = new AsyncRelayCommand(PinSelectedOfflineAsync, onError: ex => _toasts.Error(ex));
        ShowPropertiesCommand = new AsyncRelayCommand(ShowSelectedPropertiesAsync, onError: ex => _toasts.Error(ex));
        OpenMountedExplorerCommand = new RelayCommand(OpenInFileExplorer);

        Accounts.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasSelectedAccount));
        Items.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoItems));

        _accountService.AccountsChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            try { await ReloadAccountsAsync(); } catch (Exception ex) { _toasts.Error(ex); }
        });
    }

    public async Task ReloadAccountsAsync()
    {
        var all = await _accountService.GetAccountsAsync();
        var prevId = SelectedAccount?.Id;
        Accounts.Clear();
        foreach (var a in all)
        {
            Accounts.Add(a);
        }

        SelectedAccount = Accounts.FirstOrDefault(a => a.Id == prevId) ?? Accounts.FirstOrDefault();
        TargetTransferAccount = Accounts.FirstOrDefault(a => a.Id != SelectedAccount?.Id) ?? SelectedAccount;
    }

    private async Task BrowseCurrentFolderSafeAsync()
    {
        try
        {
            await BrowseCurrentFolderAsync();
        }
        catch (Exception ex)
        {
            StatusText = $"Unable to browse folder: {ex.Message}";
            _toasts.Error(ex, "Browse Folder Failed");
        }
    }

    public async Task BrowseCurrentFolderAsync()
    {
        if (SelectedAccount is null)
        {
            Items.Clear();
            StatusText = "No cloud account selected.";
            return;
        }

        IsLoading = true;
        StatusText = $"Loading {SelectedAccount.DisplayName} ({CurrentPathDisplay})...";
        try
        {
            var entries = await _fileManagerService.BrowseAsync(SelectedAccount, CurrentRelativePath);
            Items.Clear();
            foreach (var item in entries)
            {
                var prefix = string.IsNullOrWhiteSpace(CurrentRelativePath) ? string.Empty : CurrentRelativePath.Trim('/') + "/";
                var normalized = new CloudFileItem
                {
                    Name = item.Name,
                    RelativePath = (prefix + item.Name).Trim('/'),
                    IsDirectory = item.IsDirectory,
                    SizeBytes = item.SizeBytes,
                    ModifiedUtc = item.ModifiedUtc,
                    MimeType = item.MimeType,
                    ItemId = item.ItemId,
                    Hashes = item.Hashes,
                    IsPinnedOffline = item.IsPinnedOffline
                };
                Items.Add(normalized);
            }

            StatusText = $"{Items.Count} item(s) in {CurrentPathDisplay} — metadata streamed without downloading file contents.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task NavigateUpAsync()
    {
        if (string.IsNullOrWhiteSpace(CurrentRelativePath)) return;
        var trimmed = CurrentRelativePath.Trim('/');
        var idx = trimmed.LastIndexOf('/');
        CurrentRelativePath = idx < 0 ? string.Empty : trimmed[..idx];
        await BrowseCurrentFolderAsync();
    }

    public async Task OpenOrEnterAsync(CloudFileItem? item)
    {
        if (item is null || SelectedAccount is null) return;

        if (item.IsDirectory)
        {
            CurrentRelativePath = item.RelativePath;
            await BrowseCurrentFolderAsync();
            return;
        }

        var driveState = _mountManager.GetDriveState(SelectedAccount.Id);
        char? mountedLetter = driveState.Status == MountStatus.Mounted ? driveState.DriveLetter : null;

        IsLoading = true;
        StatusText = $"Opening '{item.Name}' in default Windows application...";
        try
        {
            var openedPath = await _fileManagerService.OpenCloudFileInWindowsAppAsync(SelectedAccount, item, mountedLetter);
            StatusText = $"Opened '{item.Name}' ({openedPath}).";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ExecuteSearchAsync()
    {
        if (SelectedAccount is null) return;
        if (string.IsNullOrWhiteSpace(SearchQuery))
        {
            await BrowseCurrentFolderAsync();
            return;
        }

        IsLoading = true;
        StatusText = $"Searching '{SearchQuery}' inside {CurrentPathDisplay}...";
        try
        {
            var matches = await _fileManagerService.SearchAsync(SelectedAccount, CurrentRelativePath, SearchQuery);
            Items.Clear();
            var basePrefix = string.IsNullOrWhiteSpace(CurrentRelativePath) ? string.Empty : CurrentRelativePath.Trim('/') + "/";
            foreach (var m in matches)
            {
                Items.Add(new CloudFileItem
                {
                    Name = m.Name,
                    RelativePath = (basePrefix + m.RelativePath).Trim('/'),
                    IsDirectory = m.IsDirectory,
                    SizeBytes = m.SizeBytes,
                    ModifiedUtc = m.ModifiedUtc,
                    MimeType = m.MimeType,
                    ItemId = m.ItemId,
                    Hashes = m.Hashes
                });
            }
            StatusText = $"Found {Items.Count} matching item(s) for '{SearchQuery}'.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task CreateNewFolderAsync()
    {
        if (SelectedAccount is null) return;
        var name = await _dialogs.PromptTextAsync(
            "Create New Cloud Folder",
            $"Enter a folder name to create inside {CurrentPathDisplay}:",
            "New Folder",
            "Create Folder");

        if (string.IsNullOrWhiteSpace(name)) return;

        await _fileManagerService.CreateFolderAsync(SelectedAccount, CurrentRelativePath, name);
        _toasts.Success("Folder Created", $"Created '{name}' in {CurrentPathDisplay}.");
        await BrowseCurrentFolderAsync();
    }

    private async Task UploadWithDialogAsync()
    {
        if (SelectedAccount is null) return;
        var dlg = new OpenFileDialog
        {
            Title = $"Select Files to Upload to {SelectedAccount.DisplayName} ({CurrentPathDisplay})",
            Multiselect = true
        };
        if (dlg.ShowDialog() == true && dlg.FileNames.Length > 0)
        {
            await UploadLocalPathsAsync(dlg.FileNames);
        }
    }

    public async Task UploadLocalPathsAsync(IEnumerable<string> localPaths)
    {
        if (SelectedAccount is null)
        {
            _toasts.Warning("Select Account", "Select a connected cloud account first.");
            return;
        }

        int count = 0;
        foreach (var path in localPaths)
        {
            if (File.Exists(path) || Directory.Exists(path))
            {
                await _fileManagerService.EnqueueUploadAsync(SelectedAccount, path, CurrentRelativePath);
                count++;
            }
        }

        if (count > 0)
        {
            _toasts.Success("Uploads Queued", $"Queued {count} item(s) for upload to {SelectedAccount.DisplayName}. View live progress in Transfer Manager.");
        }
    }

    private async Task DownloadSelectedAsync()
    {
        if (SelectedAccount is null || SelectedItem is null)
        {
            _toasts.Info("Select an Item", "Select a file or folder in the list first to download it.");
            return;
        }
        var dlg = new OpenFolderDialog
        {
            Title = $"Choose Local Destination Folder for '{SelectedItem.Name}'"
        };
        if (dlg.ShowDialog() == true)
        {
            await _fileManagerService.EnqueueDownloadAsync(SelectedAccount, SelectedItem, dlg.FolderName);
            _toasts.Success("Download Queued", $"Downloading '{SelectedItem.Name}' to '{dlg.FolderName}'.");
        }
    }

    private async Task RenameSelectedAsync()
    {
        if (SelectedAccount is null || SelectedItem is null)
        {
            _toasts.Info("Select an Item", "Select a file or folder first to rename it.");
            return;
        }
        var newName = await _dialogs.PromptTextAsync(
            "Rename Cloud Item",
            $"Enter a new name for '{SelectedItem.Name}':",
            SelectedItem.Name,
            "Rename");

        if (string.IsNullOrWhiteSpace(newName) || newName == SelectedItem.Name) return;

        await _fileManagerService.RenameAsync(SelectedAccount, SelectedItem, newName);
        _toasts.Success("Renamed", $"Renamed to '{newName}'.");
        await BrowseCurrentFolderAsync();
    }

    private async Task DeleteSelectedAsync()
    {
        if (SelectedAccount is null || SelectedItem is null)
        {
            _toasts.Info("Select an Item", "Select a file or folder first to delete it.");
            return;
        }

        var confirmed = await _dialogs.ConfirmAsync(
            "Confirm Permanent Cloud Deletion",
            $"Are you sure you want to delete '{SelectedItem.Name}' from '{SelectedAccount.DisplayName}'?\n\n" +
            "This operation deletes the remote item on your cloud storage provider.",
            confirmText: "Delete Permanently",
            cancelText: "Cancel",
            isDangerous: true);

        if (!confirmed) return;

        await _fileManagerService.DeleteAsync(SelectedAccount, SelectedItem);
        _toasts.Info("Deleted", $"Removed '{SelectedItem.Name}' from {SelectedAccount.DisplayName}.");
        await BrowseCurrentFolderAsync();
    }

    private async Task TransferToAnotherAccountAsync(bool moveAfterVerify)
    {
        if (SelectedAccount is null || SelectedItem is null)
        {
            _toasts.Info("Select an Item", "Select a file or folder first to copy or move.");
            return;
        }
        var destAccount = TargetTransferAccount ?? SelectedAccount;

        if (moveAfterVerify)
        {
            var confirmed = await _dialogs.ConfirmAsync(
                "Confirm Verified Cloud Move",
                $"Move '{SelectedItem.Name}' from '{SelectedAccount.DisplayName}' to '{destAccount.DisplayName}' (/{TargetTransferFolder.Trim('/')})?\n\n" +
                "LocalDrive will copy the file first, verify destination integrity, and remove the original ONLY after verification succeeds.",
                confirmText: "Copy, Verify & Move",
                cancelText: "Cancel",
                isDangerous: false);

            if (!confirmed) return;
        }

        await _fileManagerService.EnqueueCopyOrMoveBetweenAccountsAsync(
            SelectedAccount,
            SelectedItem,
            destAccount,
            TargetTransferFolder,
            moveAfterVerify);

        _toasts.Success(
            moveAfterVerify ? "Verified Move Queued" : "Cloud Copy Queued",
            $"Queued '{SelectedItem.Name}' -> {destAccount.DisplayName}. Track progress in Transfer Manager.");
    }

    private async Task PinSelectedOfflineAsync()
    {
        if (SelectedAccount is null || SelectedItem is null)
        {
            _toasts.Info("Select a File", "Select a file in the list first to keep an offline copy.");
            return;
        }
        if (SelectedItem.IsDirectory)
        {
            _toasts.Warning("Select Individual File", "Select a file to keep an offline local copy, or use Backup & Restore for full folders.");
            return;
        }

        IsLoading = true;
        StatusText = $"Syncing managed offline copy of '{SelectedItem.Name}'...";
        try
        {
            await _cacheManager.PinFileOfflineAsync(SelectedAccount, SelectedItem);
            SelectedItem.IsPinnedOffline = true;
            _toasts.Success("Available Offline", $"'{SelectedItem.Name}' is now saved in your Managed Offline Copies.");
            await BrowseCurrentFolderAsync();
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task ShowSelectedPropertiesAsync()
    {
        if (SelectedAccount is null || SelectedItem is null)
        {
            _toasts.Info("Select an Item", "Select a file or folder first to inspect its properties.");
            return;
        }

        var hashes = SelectedItem.Hashes is { Count: > 0 }
            ? string.Join("\n", SelectedItem.Hashes.Select(kv => $"• {kv.Key}: {kv.Value}"))
            : "Not reported by provider";

        var details =
            $"Name: {SelectedItem.Name}\n" +
            $"Type: {(SelectedItem.IsDirectory ? "Cloud Folder" : (string.IsNullOrWhiteSpace(SelectedItem.MimeType) ? "Cloud File" : SelectedItem.MimeType))}\n" +
            $"Cloud Path: {SelectedAccount.DisplayName}: /{SelectedItem.RelativePath}\n" +
            $"Size: {(SelectedItem.IsDirectory ? "Directory" : $"{SelectedItem.SizeFormatted} ({SelectedItem.SizeBytes:N0} bytes)")}\n" +
            $"Modified: {SelectedItem.ModifiedLocalFormatted}\n" +
            $"Kept Offline Locally: {(SelectedItem.IsPinnedOffline ? "Yes" : "No (On-Demand Streamed)")}\n" +
            $"Cloud Object ID: {SelectedItem.ItemId ?? "—"}\n" +
            $"Checksums:\n{hashes}";

        await _dialogs.ShowAlertAsync("Cloud Item Properties", details, "Close");
    }

    private void OpenInFileExplorer()
    {
        if (SelectedAccount is null) return;
        var st = _mountManager.GetDriveState(SelectedAccount.Id);
        if (st.Status != MountStatus.Mounted)
        {
            _toasts.Warning("Drive Not Mounted", $"Mount '{SelectedAccount.DisplayName}' in My Cloud Drives first to open its Windows drive letter in File Explorer.");
            return;
        }

        _fileManagerService.OpenMountedDriveInExplorer(st.DriveLetter, CurrentRelativePath);
    }
}
