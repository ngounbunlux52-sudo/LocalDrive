using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class DriveRowViewModel : ObservableObject
{
    public CloudAccount Account { get; }
    public MountConfiguration Config { get; }

    private char _selectedDriveLetter;
    private string _volumeName;
    private string _cloudRootFolder;
    private string _customCacheFolder;
    private double _cacheSizeTargetGb;
    private double _minFreeSpaceGb;
    private bool _isReadOnly;
    private bool _autoMountOnStartup;
    private bool _autoReconnect;
    private bool _presentAsNetworkDrive;
    private MountStatus _mountStatus;
    private string _statusBadgeText = "Unmounted";
    private int _pendingUploadsCount;

    public ObservableCollection<char> EligibleDriveLetters { get; } = new();

    public char SelectedDriveLetter
    {
        get => _selectedDriveLetter;
        set { if (SetProperty(ref _selectedDriveLetter, value)) Config.DriveLetter = value; }
    }

    public string VolumeName
    {
        get => _volumeName;
        set { if (SetProperty(ref _volumeName, value)) Config.VolumeName = value; }
    }

    public string CloudRootFolder
    {
        get => _cloudRootFolder;
        set { if (SetProperty(ref _cloudRootFolder, value)) Config.CloudRootFolder = value; }
    }

    public string CustomCacheFolder
    {
        get => _customCacheFolder;
        set
        {
            if (SetProperty(ref _customCacheFolder, value))
            {
                Config.CustomCacheFolder = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            }
        }
    }

    public double CacheSizeTargetGb
    {
        get => _cacheSizeTargetGb;
        set
        {
            var clamped = Math.Clamp(value, 0.25, 2048);
            if (SetProperty(ref _cacheSizeTargetGb, clamped))
            {
                Config.CacheSizeTargetBytes = (long)(clamped * 1024 * 1024 * 1024);
            }
        }
    }

    public double MinFreeSpaceGb
    {
        get => _minFreeSpaceGb;
        set
        {
            var clamped = Math.Clamp(value, 0.25, 2048);
            if (SetProperty(ref _minFreeSpaceGb, clamped))
            {
                Config.MinFreeDiskSpaceBytes = (long)(clamped * 1024 * 1024 * 1024);
            }
        }
    }

    public bool IsReadOnly
    {
        get => _isReadOnly;
        set
        {
            if (SetProperty(ref _isReadOnly, value))
            {
                Config.IsReadOnly = value;
                OnPropertyChanged(nameof(AccessModeLabel));
            }
        }
    }

    public string AccessModeLabel => IsReadOnly ? "Read-Only (Safe Testing)" : "Read-Write Enabled";

    public bool AutoMountOnStartup
    {
        get => _autoMountOnStartup;
        set { if (SetProperty(ref _autoMountOnStartup, value)) Config.AutoMountOnStartup = value; }
    }

    public bool AutoReconnect
    {
        get => _autoReconnect;
        set { if (SetProperty(ref _autoReconnect, value)) Config.AutoReconnect = value; }
    }

    public bool PresentAsNetworkDrive
    {
        get => _presentAsNetworkDrive;
        set { if (SetProperty(ref _presentAsNetworkDrive, value)) Config.PresentAsNetworkDrive = value; }
    }

    public MountStatus MountStatus
    {
        get => _mountStatus;
        private set
        {
            if (SetProperty(ref _mountStatus, value))
            {
                OnPropertyChanged(nameof(IsMounted));
                OnPropertyChanged(nameof(CanEditMountSettings));
            }
        }
    }

    public bool IsMounted => MountStatus == MountStatus.Mounted;
    public bool CanEditMountSettings => MountStatus is MountStatus.Unmounted or MountStatus.Faulted;

    public string StatusBadgeText
    {
        get => _statusBadgeText;
        private set => SetProperty(ref _statusBadgeText, value);
    }

    public int PendingUploadsCount
    {
        get => _pendingUploadsCount;
        private set => SetProperty(ref _pendingUploadsCount, value);
    }

    public string QuotaSummaryText => Account.Quota is { IsAvailable: true } q
        ? $"{q.UsedFormatted} used of {q.TotalFormatted} ({q.FreeFormatted} free)"
        : "Quota: Unavailable";

    public DriveRowViewModel(CloudAccount account, MountConfiguration config, MountedDriveState state, IReadOnlyList<char> availableLetters)
    {
        Account = account;
        Config = config;
        _selectedDriveLetter = char.ToUpperInvariant(config.DriveLetter);
        _volumeName = config.VolumeName;
        _cloudRootFolder = config.CloudRootFolder;
        _customCacheFolder = config.CustomCacheFolder ?? string.Empty;
        _cacheSizeTargetGb = Math.Round(config.CacheSizeTargetBytes / (1024.0 * 1024 * 1024), 2);
        _minFreeSpaceGb = Math.Round(config.MinFreeDiskSpaceBytes / (1024.0 * 1024 * 1024), 2);
        _isReadOnly = config.IsReadOnly;
        _autoMountOnStartup = config.AutoMountOnStartup;
        _autoReconnect = config.AutoReconnect;
        _presentAsNetworkDrive = config.PresentAsNetworkDrive;

        var letters = availableLetters.Append(_selectedDriveLetter).Distinct().OrderBy(c => c);
        foreach (var l in letters)
        {
            EligibleDriveLetters.Add(l);
        }

        ApplyLiveState(state);
    }

    public void ApplyLiveState(MountedDriveState state)
    {
        MountStatus = state.Status;
        PendingUploadsCount = state.TotalPendingUploads;
        StatusBadgeText = state.Status switch
        {
            MountStatus.Mounted => $"Mounted on {Config.DriveColon} ({(Config.IsReadOnly ? "Read-Only" : "Read-Write")})",
            MountStatus.Mounting => $"Mounting {Config.DriveColon}...",
            MountStatus.Reconnecting => $"Reconnecting ({state.ReconnectAttempts}/5)...",
            MountStatus.Unmounting => "Unmounting safely...",
            MountStatus.Faulted => $"Error: {state.LastErrorMessage ?? "Mount faulted"}",
            _ => "Unmounted"
        };
    }
}

public sealed class CloudDrivesViewModel : ObservableObject
{
    private readonly IAccountService _accountService;
    private readonly IMountManager _mountManager;
    private readonly IFileManagerService _fileManagerService;
    private readonly ModernDialogService _dialogs;
    private readonly ToastNotificationService _toasts;
    private readonly Action _navigateAddAccount;

    private string _reauthSignInUrl = string.Empty;
    private string _reauthTargetName = string.Empty;
    private CancellationTokenSource? _reauthCts;

    public ObservableCollection<DriveRowViewModel> Drives { get; } = new();
    public bool HasNoDrives => Drives.Count == 0;

    public string ReauthSignInUrl
    {
        get => _reauthSignInUrl;
        private set
        {
            if (SetProperty(ref _reauthSignInUrl, value))
            {
                OnPropertyChanged(nameof(HasReauthSignInUrl));
            }
        }
    }

    public bool HasReauthSignInUrl => !string.IsNullOrWhiteSpace(ReauthSignInUrl);

    public string ReauthTargetName
    {
        get => _reauthTargetName;
        private set => SetProperty(ref _reauthTargetName, value);
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand SaveRowConfigCommand { get; }
    public AsyncRelayCommand ToggleWriteAccessCommand { get; }
    public AsyncRelayCommand MountDriveCommand { get; }
    public AsyncRelayCommand UnmountDriveCommand { get; }
    public RelayCommand OpenExplorerCommand { get; }
    public RelayCommand BrowseCacheFolderCommand { get; }
    public AsyncRelayCommand TestAccountCommand { get; }
    public AsyncRelayCommand RenameAccountCommand { get; }
    public AsyncRelayCommand ReauthenticateCommand { get; }
    public AsyncRelayCommand CopyReauthLinkOnlyCommand { get; }
    public RelayCommand CopyCurrentReauthUrlCommand { get; }
    public RelayCommand CancelReauthCommand { get; }
    public AsyncRelayCommand DisconnectAccountCommand { get; }
    public RelayCommand AddAccountNavCommand { get; }

    public CloudDrivesViewModel(
        IAccountService accountService,
        IMountManager mountManager,
        IFileManagerService fileManagerService,
        ModernDialogService dialogs,
        ToastNotificationService toasts,
        Action navigateAddAccount)
    {
        _accountService = accountService;
        _mountManager = mountManager;
        _fileManagerService = fileManagerService;
        _dialogs = dialogs;
        _toasts = toasts;
        _navigateAddAccount = navigateAddAccount;

        RefreshCommand = new AsyncRelayCommand(LoadDrivesAsync, onError: ex => _toasts.Error(ex));
        SaveRowConfigCommand = new AsyncRelayCommand(p => SaveRowAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        ToggleWriteAccessCommand = new AsyncRelayCommand(p => ToggleWriteModeAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        MountDriveCommand = new AsyncRelayCommand(p => MountRowAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        UnmountDriveCommand = new AsyncRelayCommand(p => UnmountRowAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        OpenExplorerCommand = new RelayCommand(p =>
        {
            if (p is DriveRowViewModel row && row.IsMounted)
            {
                _fileManagerService.OpenMountedDriveInExplorer(row.SelectedDriveLetter);
            }
        });
        BrowseCacheFolderCommand = new RelayCommand(p =>
        {
            if (p is not DriveRowViewModel row) return;
            var dlg = new OpenFolderDialog { Title = $"Select Physical Disk Cache Folder for {row.Account.DisplayName}" };
            if (dlg.ShowDialog() == true)
            {
                row.CustomCacheFolder = dlg.FolderName;
            }
        });
        TestAccountCommand = new AsyncRelayCommand(p => TestConnectivityAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        RenameAccountCommand = new AsyncRelayCommand(p => RenameAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        ReauthenticateCommand = new AsyncRelayCommand(p => ReauthAsync(p as DriveRowViewModel, autoOpenBrowser: true), onError: ex => _toasts.Error(ex));
        CopyReauthLinkOnlyCommand = new AsyncRelayCommand(p => ReauthAsync(p as DriveRowViewModel, autoOpenBrowser: false), onError: ex => _toasts.Error(ex));
        CopyCurrentReauthUrlCommand = new RelayCommand(() =>
        {
            if (!string.IsNullOrWhiteSpace(ReauthSignInUrl))
            {
                try { Clipboard.SetDataObject(ReauthSignInUrl, copy: true); } catch { }
                _toasts.Success("Sign-In Link Copied", "Paste the copied OAuth link into any browser window to reauthenticate.");
            }
        });
        CancelReauthCommand = new RelayCommand(() => _reauthCts?.Cancel());
        DisconnectAccountCommand = new AsyncRelayCommand(p => DisconnectAsync(p as DriveRowViewModel), onError: ex => _toasts.Error(ex));
        AddAccountNavCommand = new RelayCommand(_navigateAddAccount);

        Drives.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoDrives));

        _accountService.AccountsChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            try { await LoadDrivesAsync(); } catch (Exception ex) { _toasts.Error(ex); }
        });
        _mountManager.MountStatesChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(SyncLiveMountStates);
    }

    public async Task LoadDrivesAsync()
    {
        var accounts = await _accountService.GetAccountsAsync();
        var configs = await _mountManager.GetConfigurationsAsync();
        var usedByConfigs = configs.Select(c => char.ToUpperInvariant(c.DriveLetter)).ToHashSet();

        Drives.Clear();
        foreach (var account in accounts)
        {
            var cfg = await _mountManager.GetOrCreateConfigurationAsync(account);
            var others = usedByConfigs.Where(c => c != char.ToUpperInvariant(cfg.DriveLetter)).ToArray();
            var available = DriveLetterValidator.GetAvailableDriveLetters(others);
            var state = _mountManager.GetDriveState(account.Id);
            Drives.Add(new DriveRowViewModel(account, cfg, state, available));
        }
    }

    private void SyncLiveMountStates()
    {
        foreach (var row in Drives)
        {
            row.ApplyLiveState(_mountManager.GetDriveState(row.Account.Id));
        }
    }

    private async Task SaveRowAsync(DriveRowViewModel? row)
    {
        if (row is null) return;
        await _mountManager.SaveConfigurationAsync(row.Config);
        await _accountService.UpdateDefaultRootFolderAsync(row.Account.Id, row.CloudRootFolder);
        _toasts.Success("Settings Saved", $"Saved virtual drive configuration ({row.Config.DriveColon}) for {row.Account.DisplayName}.");
    }

    private async Task ToggleWriteModeAsync(DriveRowViewModel? row)
    {
        if (row is null) return;

        if (row.IsReadOnly)
        {
            // User wants to switch from Read-Only to Read-Write: require explicit safety confirmation!
            var confirmed = await _dialogs.ConfirmAsync(
                "Enable Read-Write Cloud Access?",
                $"You are enabling full Read-Write access for '{row.Account.DisplayName}' ({row.Config.DriveColon}).\n\n" +
                "IMPORTANT SAFETY NOTICE:\n" +
                "• Deleting or overwriting a file on a writable virtual drive inside Windows File Explorer will ALSO delete or overwrite the remote file in your cloud storage.\n" +
                "• We recommend verifying initial setup using a dedicated test folder before working with irreplaceable files.\n\n" +
                "Do you want to enable Read-Write access on this virtual drive?",
                confirmText: "Enable Write Access",
                cancelText: "Keep Read-Only",
                isDangerous: true);

            if (!confirmed) return;

            row.IsReadOnly = false;
            row.Config.HasUserConfirmedWriteAccess = true;
            row.Config.WriteAccessConfirmedUtc = DateTimeOffset.UtcNow;
        }
        else
        {
            row.IsReadOnly = true;
        }

        await _mountManager.SaveConfigurationAsync(row.Config);
        _toasts.Info("Access Mode Updated", row.IsReadOnly
            ? $"Switched {row.Account.DisplayName} to Read-Only safe mode (applies on next mount)."
            : $"Enabled Read-Write mode for {row.Account.DisplayName} (applies on next mount).");
    }

    private async Task MountRowAsync(DriveRowViewModel? row)
    {
        if (row is null) return;
        await _mountManager.SaveConfigurationAsync(row.Config);
        var state = await _mountManager.MountAsync(row.Account.Id);
        row.ApplyLiveState(state);
        _toasts.Success("Virtual Drive Mounted", $"{row.Account.DisplayName} is now live in Windows File Explorer at {row.Config.DriveColon}.");
    }

    private async Task UnmountRowAsync(DriveRowViewModel? row)
    {
        if (row is null) return;
        try
        {
            await _mountManager.UnmountAsync(row.Account.Id, flushPendingUploadsFirst: true, forceIfOpenFiles: false);
            row.ApplyLiveState(_mountManager.GetDriveState(row.Account.Id));
            _toasts.Info("Drive Unmounted", $"Safely unmounted {row.Config.DriveColon} ({row.Account.DisplayName}).");
        }
        catch (Exception ex)
        {
            var force = await _dialogs.ConfirmAsync(
                "Active Files or Pending Uploads Detected",
                $"{ex.Message}\n\nDo you want to force unmount now? (Any dirty cached files remain safely preserved in the VFS cache for the next mount.)",
                confirmText: "Force Unmount",
                cancelText: "Keep Mounted",
                isDangerous: true);

            if (force)
            {
                await _mountManager.UnmountAsync(row.Account.Id, flushPendingUploadsFirst: false, forceIfOpenFiles: true);
                row.ApplyLiveState(_mountManager.GetDriveState(row.Account.Id));
            }
        }
    }

    private async Task TestConnectivityAsync(DriveRowViewModel? row)
    {
        if (row is null) return;
        var (ok, msg) = await _accountService.TestAndRefreshAccountAsync(row.Account.Id);
        if (ok)
            _toasts.Success("Connectivity Verified", $"{row.Account.DisplayName}: {msg}");
        else
            _toasts.Warning("Connection Issue", $"{row.Account.DisplayName}: {msg}");
    }

    private async Task RenameAsync(DriveRowViewModel? row)
    {
        if (row is null) return;
        var newName = await _dialogs.PromptTextAsync(
            "Rename Cloud Account",
            "Enter a new display name for this cloud account:",
            row.Account.DisplayName,
            "Rename");

        if (!string.IsNullOrWhiteSpace(newName))
        {
            await _accountService.RenameAccountAsync(row.Account.Id, newName);
            _toasts.Success("Account Renamed", $"Updated display name to '{newName}'.");
        }
    }

    private async Task ReauthAsync(DriveRowViewModel? row, bool autoOpenBrowser)
    {
        if (row is null) return;

        _reauthCts?.Cancel();
        _reauthCts = new CancellationTokenSource();
        var userCts = _reauthCts;
        using var timeoutCts = new CancellationTokenSource(AddAccountViewModel.SignInTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, timeoutCts.Token);
        ReauthTargetName = row.Account.DisplayName;
        ReauthSignInUrl = string.Empty;

        if (autoOpenBrowser)
        {
            _toasts.Info("Browser Sign-In", $"Opening sign-in for {row.Account.DisplayName} in your default browser. Choose the same account that was originally connected.");
        }
        else
        {
            _toasts.Info("Generating Sign-In Link", $"Generating a sign-in link for {row.Account.DisplayName}...");
        }

        try
        {
            await _accountService.ReauthenticateAccountAsync(
                row.Account.Id,
                ct: linkedCts.Token,
                autoOpenBrowser: autoOpenBrowser,
                onOAuthSignInUrlReady: url =>
                {
                    Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        ReauthSignInUrl = url;
                        if (!autoOpenBrowser)
                        {
                            try { Clipboard.SetDataObject(url, copy: true); } catch { }
                            _toasts.Success("Reauth Link Copied", "Paste the copied link into the browser where that account is signed in.");
                        }
                    });
                });

            ReauthSignInUrl = string.Empty;
            _toasts.Success("Reauthenticated", $"OAuth 2.0 session refreshed for {row.Account.DisplayName}.");
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !userCts.IsCancellationRequested)
        {
            _toasts.Warning("Sign-In Timed Out", $"No browser response within {(int)AddAccountViewModel.SignInTimeout.TotalMinutes} minutes. If Google showed an error page, see Add Account > 'Google OAuth Error Troubleshooting Guide'.");
        }
        catch (OperationCanceledException)
        {
            _toasts.Info("Reauthentication Canceled", "Canceled OAuth reauthentication. The existing connection was not changed.");
        }
        finally
        {
            ReauthSignInUrl = string.Empty;
            if (ReferenceEquals(_reauthCts, userCts))
            {
                _reauthCts = null;
            }
            userCts.Dispose();
        }
    }

    private async Task DisconnectAsync(DriveRowViewModel? row)
    {
        if (row is null) return;
        var confirmed = await _dialogs.ConfirmAsync(
            "Disconnect Cloud Account?",
            $"Disconnect '{row.Account.DisplayName}' from LocalDrive?\n\n" +
            "• If mounted, the virtual drive will be safely unmounted first.\n" +
            "• Local encrypted tokens for this connection will be removed.\n" +
            "• None of your files in the cloud will be deleted.",
            confirmText: "Disconnect Account",
            cancelText: "Cancel",
            isDangerous: true);

        if (!confirmed) return;

        if (row.IsMounted)
        {
            await _mountManager.UnmountAsync(row.Account.Id, flushPendingUploadsFirst: true, forceIfOpenFiles: true);
        }

        await _accountService.DisconnectAccountAsync(row.Account.Id);
        _toasts.Info("Account Disconnected", $"Removed '{row.Account.DisplayName}'. Remote cloud storage was left untouched.");
    }
}
