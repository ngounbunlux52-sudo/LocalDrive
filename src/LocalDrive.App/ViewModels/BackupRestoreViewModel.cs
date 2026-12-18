using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class BackupRestoreViewModel : ObservableObject
{
    private readonly IBackupService _backupService;
    private readonly IAccountService _accountService;
    private readonly ModernDialogService _dialogs;
    private readonly ToastNotificationService _toasts;

    private string _newJobName = "Documents Cloud Backup";
    private BackupDirection _selectedDirection = BackupDirection.LocalToCloud;
    private CloudAccount? _selectedAccount;
    private string _localFolderPath = string.Empty;
    private string _cloudFolderPath = "LocalDrive-Backups";
    private BackupScheduleKind _selectedSchedule = BackupScheduleKind.Daily;
    private bool _verifyAfterCopy = true;

    public ObservableCollection<BackupJob> Jobs { get; } = new();
    public ObservableCollection<CloudAccount> Accounts { get; } = new();
    public bool HasNoJobs => Jobs.Count == 0;
    public IReadOnlyList<BackupDirection> Directions { get; } = Enum.GetValues<BackupDirection>();
    public IReadOnlyList<BackupScheduleKind> Schedules { get; } = Enum.GetValues<BackupScheduleKind>();

    public string NewJobName { get => _newJobName; set => SetProperty(ref _newJobName, value); }
    public BackupDirection SelectedDirection { get => _selectedDirection; set => SetProperty(ref _selectedDirection, value); }
    public CloudAccount? SelectedAccount { get => _selectedAccount; set => SetProperty(ref _selectedAccount, value); }
    public string LocalFolderPath { get => _localFolderPath; set => SetProperty(ref _localFolderPath, value); }
    public string CloudFolderPath { get => _cloudFolderPath; set => SetProperty(ref _cloudFolderPath, value); }
    public BackupScheduleKind SelectedSchedule { get => _selectedSchedule; set => SetProperty(ref _selectedSchedule, value); }
    public bool VerifyAfterCopy { get => _verifyAfterCopy; set => SetProperty(ref _verifyAfterCopy, value); }

    public RelayCommand BrowseLocalFolderCommand { get; }
    public AsyncRelayCommand CreateBackupJobCommand { get; }
    public AsyncRelayCommand RunBackupNowCommand { get; }
    public AsyncRelayCommand RestoreBackupCommand { get; }
    public AsyncRelayCommand DeleteBackupJobCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }

    public BackupRestoreViewModel(
        IBackupService backupService,
        IAccountService accountService,
        ModernDialogService dialogs,
        ToastNotificationService toasts)
    {
        _backupService = backupService;
        _accountService = accountService;
        _dialogs = dialogs;
        _toasts = toasts;

        BrowseLocalFolderCommand = new RelayCommand(() =>
        {
            var dlg = new OpenFolderDialog
            {
                Title = SelectedDirection == BackupDirection.LocalToCloud
                    ? "Select Local Folder to Back Up to Cloud"
                    : "Select Physical External Hard Drive Folder for Cloud Backup"
            };
            if (dlg.ShowDialog() == true)
            {
                LocalFolderPath = dlg.FolderName;
            }
        });

        CreateBackupJobCommand = new AsyncRelayCommand(CreateJobAsync, onError: ex => _toasts.Error(ex));
        RunBackupNowCommand = new AsyncRelayCommand(p => RunNowAsync(p as BackupJob), onError: ex => _toasts.Error(ex));
        RestoreBackupCommand = new AsyncRelayCommand(p => RestoreAsync(p as BackupJob), onError: ex => _toasts.Error(ex));
        DeleteBackupJobCommand = new AsyncRelayCommand(p => DeleteAsync(p as BackupJob), onError: ex => _toasts.Error(ex));
        RefreshCommand = new AsyncRelayCommand(LoadAsync, onError: ex => _toasts.Error(ex));

        Jobs.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasNoJobs));
        _backupService.BackupsUpdated += (_, _) => Application.Current?.Dispatcher.InvokeAsync(LoadJobsOnlyAsync);
        _accountService.AccountsChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(LoadAsync);
    }

    public async Task LoadAsync()
    {
        var accs = await _accountService.GetAccountsAsync();
        var prevId = SelectedAccount?.Id;
        Accounts.Clear();
        foreach (var a in accs) Accounts.Add(a);
        SelectedAccount = Accounts.FirstOrDefault(a => a.Id == prevId) ?? Accounts.FirstOrDefault();
        await LoadJobsOnlyAsync();
    }

    private async Task LoadJobsOnlyAsync()
    {
        var list = await _backupService.GetBackupJobsAsync();
        Jobs.Clear();
        foreach (var j in list) Jobs.Add(j);
    }

    private async Task CreateJobAsync()
    {
        if (SelectedAccount is null)
        {
            _toasts.Warning("Account Required", "Connect a cloud account before creating a backup job.");
            return;
        }
        if (string.IsNullOrWhiteSpace(LocalFolderPath))
        {
            _toasts.Warning("Folder Required", "Select a local or external drive folder.");
            return;
        }

        var job = new BackupJob
        {
            Name = string.IsNullOrWhiteSpace(NewJobName) ? "Backup Job" : NewJobName.Trim(),
            Direction = SelectedDirection,
            AccountId = SelectedAccount.Id,
            LocalFolderPath = LocalFolderPath.Trim(),
            CloudFolderPath = CloudFolderPath.Trim(),
            Schedule = SelectedSchedule,
            VerifyIntegrityAfterCopy = VerifyAfterCopy,
            IsEnabled = true
        };

        await _backupService.SaveBackupJobAsync(job);
        _toasts.Success("Backup Job Created", $"Saved non-destructive backup job '{job.Name}'.");
        await LoadJobsOnlyAsync();
    }

    private async Task RunNowAsync(BackupJob? job)
    {
        if (job is null) return;
        _toasts.Info("Backup Started", $"Running non-destructive copy & verification for '{job.Name}'...");
        await _backupService.RunBackupNowAsync(job.Id);
        _toasts.Success("Backup Verified", $"Completed and verified backup '{job.Name}'.");
    }

    private async Task RestoreAsync(BackupJob? job)
    {
        if (job is null) return;
        var dlg = new OpenFolderDialog
        {
            Title = $"Choose Restore Destination Folder for '{job.Name}' (Cancel to use original path)"
        };
        string? customDest = dlg.ShowDialog() == true ? dlg.FolderName : job.LocalFolderPath;

        var confirmed = await _dialogs.ConfirmAsync(
            "Confirm Non-Destructive Backup Restore",
            $"Restore backed-up files for '{job.Name}' into:\n{customDest}\n\nExisting files not in the backup will NOT be deleted.",
            confirmText: "Restore Files",
            cancelText: "Cancel");

        if (!confirmed) return;

        await _backupService.RestoreBackupAsync(job.Id, customDest);
        _toasts.Success("Restore Complete", $"Restored backed-up files for '{job.Name}'.");
    }

    private async Task DeleteAsync(BackupJob? job)
    {
        if (job is null) return;
        var confirmed = await _dialogs.ConfirmAsync(
            "Remove Backup Schedule?",
            $"Remove backup job '{job.Name}' from LocalDrive? (No local or cloud files will be deleted.)",
            confirmText: "Remove Job",
            isDangerous: true);

        if (!confirmed) return;
        await _backupService.DeleteBackupJobAsync(job.Id);
        await LoadJobsOnlyAsync();
    }
}
