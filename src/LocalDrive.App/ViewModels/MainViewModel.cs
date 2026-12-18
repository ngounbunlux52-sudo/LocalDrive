using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Accounts;

namespace LocalDrive.App.ViewModels;

public enum NavigationSection
{
    Dashboard,
    MyCloudDrives,
    AddAccount,
    FileManager,
    TransferManager,
    BackupRestore,
    StorageAnalytics,
    CacheManagement,
    ActivityLogs,
    Settings,
    AboutUpdates
}

public sealed class MainViewModel : ObservableObject
{
    private readonly IMountManager _mountManager;
    private readonly ITransferManager _transferManager;

    private NavigationSection _selectedSection = NavigationSection.Dashboard;
    private ObservableObject _currentViewModel;
    private string _footerMountedSummary = "0 Drives Mounted";
    private string _footerSpeedSummary = "↑ 0 B/s   ↓ 0 B/s";

    public SetupWizardViewModel SetupWizard { get; }
    public ModernDialogService Dialogs { get; }
    public ToastNotificationService Toasts { get; }

    public DashboardViewModel DashboardVm { get; }
    public CloudDrivesViewModel CloudDrivesVm { get; }
    public AddAccountViewModel AddAccountVm { get; }
    public FileManagerViewModel FileManagerVm { get; }
    public TransferManagerViewModel TransferManagerVm { get; }
    public BackupRestoreViewModel BackupRestoreVm { get; }
    public StorageAnalyticsViewModel StorageAnalyticsVm { get; }
    public CacheManagementViewModel CacheManagementVm { get; }
    public ActivityLogsViewModel ActivityLogsVm { get; }
    public SettingsViewModel SettingsVm { get; }
    public AboutUpdatesViewModel AboutUpdatesVm { get; }

    public NavigationSection SelectedSection
    {
        get => _selectedSection;
        set
        {
            if (SetProperty(ref _selectedSection, value))
            {
                SwitchSection(value);
                OnPropertyChanged(nameof(IsDashboardSelected));
                OnPropertyChanged(nameof(IsDrivesSelected));
                OnPropertyChanged(nameof(IsAddAccountSelected));
                OnPropertyChanged(nameof(IsFileManagerSelected));
                OnPropertyChanged(nameof(IsTransfersSelected));
                OnPropertyChanged(nameof(IsBackupSelected));
                OnPropertyChanged(nameof(IsAnalyticsSelected));
                OnPropertyChanged(nameof(IsCacheSelected));
                OnPropertyChanged(nameof(IsLogsSelected));
                OnPropertyChanged(nameof(IsSettingsSelected));
                OnPropertyChanged(nameof(IsAboutSelected));
            }
        }
    }

    public bool IsDashboardSelected { get => SelectedSection == NavigationSection.Dashboard; set { if (value) SelectedSection = NavigationSection.Dashboard; } }
    public bool IsDrivesSelected { get => SelectedSection == NavigationSection.MyCloudDrives; set { if (value) SelectedSection = NavigationSection.MyCloudDrives; } }
    public bool IsAddAccountSelected { get => SelectedSection == NavigationSection.AddAccount; set { if (value) SelectedSection = NavigationSection.AddAccount; } }
    public bool IsFileManagerSelected { get => SelectedSection == NavigationSection.FileManager; set { if (value) SelectedSection = NavigationSection.FileManager; } }
    public bool IsTransfersSelected { get => SelectedSection == NavigationSection.TransferManager; set { if (value) SelectedSection = NavigationSection.TransferManager; } }
    public bool IsBackupSelected { get => SelectedSection == NavigationSection.BackupRestore; set { if (value) SelectedSection = NavigationSection.BackupRestore; } }
    public bool IsAnalyticsSelected { get => SelectedSection == NavigationSection.StorageAnalytics; set { if (value) SelectedSection = NavigationSection.StorageAnalytics; } }
    public bool IsCacheSelected { get => SelectedSection == NavigationSection.CacheManagement; set { if (value) SelectedSection = NavigationSection.CacheManagement; } }
    public bool IsLogsSelected { get => SelectedSection == NavigationSection.ActivityLogs; set { if (value) SelectedSection = NavigationSection.ActivityLogs; } }
    public bool IsSettingsSelected { get => SelectedSection == NavigationSection.Settings; set { if (value) SelectedSection = NavigationSection.Settings; } }
    public bool IsAboutSelected { get => SelectedSection == NavigationSection.AboutUpdates; set { if (value) SelectedSection = NavigationSection.AboutUpdates; } }

    public ObservableObject CurrentViewModel
    {
        get => _currentViewModel;
        private set => SetProperty(ref _currentViewModel, value);
    }

    public string FooterMountedSummary { get => _footerMountedSummary; private set => SetProperty(ref _footerMountedSummary, value); }
    public string FooterSpeedSummary { get => _footerSpeedSummary; private set => SetProperty(ref _footerSpeedSummary, value); }

    public RelayCommand DismissToastCommand { get; }

    public MainViewModel(
        IDependencyManager dependencyManager,
        IAccountService accountService,
        IMountManager mountManager,
        ICacheManager cacheManager,
        IFileManagerService fileManagerService,
        ITransferManager transferManager,
        IBackupService backupService,
        ISettingsService settingsService,
        IStartupRegistrationService startupService,
        IUpdateService updateService,
        IRcloneClient rcloneClient,
        ISecretStore secretStore,
        GoogleOAuthCredentialService googleCredentials,
        IActivityLogger activityLogger,
        ModernDialogService dialogs,
        ToastNotificationService toasts,
        Func<Task>? requestGracefulExitAsync = null)
    {
        _mountManager = mountManager;
        _transferManager = transferManager;
        Dialogs = dialogs;
        Toasts = toasts;

        SetupWizard = new SetupWizardViewModel(
            dependencyManager,
            settingsService,
            toasts,
            () => SelectedSection = NavigationSection.AddAccount);

        AddAccountVm = new AddAccountViewModel(
            accountService,
            mountManager,
            secretStore,
            googleCredentials,
            dialogs,
            toasts,
            () => SelectedSection = NavigationSection.MyCloudDrives,
            fileManagerService);

        DashboardVm = new DashboardViewModel(
            accountService,
            mountManager,
            transferManager,
            cacheManager,
            activityLogger,
            toasts,
            () => SelectedSection = NavigationSection.AddAccount,
            async () =>
            {
                SelectedSection = NavigationSection.AddAccount;
                await AddAccountVm.StartQuickGoogleSignInAsync();
            });

        CloudDrivesVm = new CloudDrivesViewModel(
            accountService,
            mountManager,
            fileManagerService,
            dialogs,
            toasts,
            () => SelectedSection = NavigationSection.AddAccount);

        FileManagerVm = new FileManagerViewModel(
            accountService,
            mountManager,
            fileManagerService,
            cacheManager,
            dialogs,
            toasts);

        TransferManagerVm = new TransferManagerViewModel(
            transferManager,
            settingsService,
            toasts);

        BackupRestoreVm = new BackupRestoreViewModel(
            backupService,
            accountService,
            dialogs,
            toasts);

        StorageAnalyticsVm = new StorageAnalyticsViewModel(
            accountService,
            cacheManager,
            rcloneClient,
            toasts);

        CacheManagementVm = new CacheManagementViewModel(
            cacheManager,
            mountManager,
            settingsService,
            dialogs,
            toasts);

        ActivityLogsVm = new ActivityLogsViewModel(
            activityLogger,
            toasts);

        SettingsVm = new SettingsViewModel(
            settingsService,
            startupService,
            dependencyManager,
            toasts,
            () =>
            {
                SetupWizard.IsWizardOpen = true;
                _ = SetupWizard.CheckDependenciesAsync();
            });

        AboutUpdatesVm = new AboutUpdatesViewModel(
            updateService,
            dependencyManager,
            settingsService,
            dialogs,
            toasts,
            requestGracefulExitAsync);

        _currentViewModel = DashboardVm;

        DismissToastCommand = new RelayCommand(p =>
        {
            if (p is ToastItem item)
            {
                Toasts.Dismiss(item);
            }
        });

        _mountManager.MountStatesChanged += (_, _) => Application.Current?.Dispatcher.InvokeAsync(UpdateFooter);
        _transferManager.TransfersUpdated += (_, _) => Application.Current?.Dispatcher.InvokeAsync(UpdateFooter);
    }

    public async Task InitializeAsync()
    {
        await SetupWizard.InitializeFirstLaunchCheckAsync();
        await DashboardVm.RefreshSnapshotAsync();
        await CloudDrivesVm.LoadDrivesAsync();
        UpdateFooter();
    }

    private void SwitchSection(NavigationSection section)
    {
        switch (section)
        {
            case NavigationSection.Dashboard:
                CurrentViewModel = DashboardVm;
                _ = RunSafeSectionLoadAsync(DashboardVm.RefreshSnapshotAsync, "Dashboard");
                break;
            case NavigationSection.MyCloudDrives:
                CurrentViewModel = CloudDrivesVm;
                _ = RunSafeSectionLoadAsync(CloudDrivesVm.LoadDrivesAsync, "My Cloud Drives");
                break;
            case NavigationSection.AddAccount:
                CurrentViewModel = AddAccountVm;
                break;
            case NavigationSection.FileManager:
                CurrentViewModel = FileManagerVm;
                _ = RunSafeSectionLoadAsync(FileManagerVm.ReloadAccountsAsync, "File Manager");
                break;
            case NavigationSection.TransferManager:
                CurrentViewModel = TransferManagerVm;
                TransferManagerVm.RefreshList();
                break;
            case NavigationSection.BackupRestore:
                CurrentViewModel = BackupRestoreVm;
                _ = RunSafeSectionLoadAsync(BackupRestoreVm.LoadAsync, "Backup & Restore");
                break;
            case NavigationSection.StorageAnalytics:
                CurrentViewModel = StorageAnalyticsVm;
                _ = RunSafeSectionLoadAsync(StorageAnalyticsVm.LoadAnalyticsAsync, "Storage Analytics");
                break;
            case NavigationSection.CacheManagement:
                CurrentViewModel = CacheManagementVm;
                _ = RunSafeSectionLoadAsync(CacheManagementVm.LoadCacheStateAsync, "Cache Management");
                break;
            case NavigationSection.ActivityLogs:
                CurrentViewModel = ActivityLogsVm;
                _ = RunSafeSectionLoadAsync(ActivityLogsVm.LoadLogsAsync, "Activity & Logs");
                break;
            case NavigationSection.Settings:
                CurrentViewModel = SettingsVm;
                _ = RunSafeSectionLoadAsync(SettingsVm.LoadAsync, "Settings");
                break;
            case NavigationSection.AboutUpdates:
                CurrentViewModel = AboutUpdatesVm;
                _ = RunSafeSectionLoadAsync(AboutUpdatesVm.LoadEngineDetailsAsync, "About & Updates");
                break;
        }
    }

    private async Task RunSafeSectionLoadAsync(Func<Task> loadAction, string sectionName)
    {
        try
        {
            await loadAction();
        }
        catch (Exception ex)
        {
            Toasts.Error(ex, $"Could Not Load {sectionName}");
        }
    }

    private void UpdateFooter()
    {
        var states = _mountManager.GetActiveStates();
        var mounted = states.Where(s => s.Status == MountStatus.Mounted).ToList();
        FooterMountedSummary = mounted.Count == 1 ? "1 Virtual Drive Mounted" : $"{mounted.Count} Virtual Drives Mounted";

        double up = _transferManager.CurrentUploadSpeedBytesPerSec + mounted.Sum(s => s.UploadSpeedBytesPerSec);
        double down = _transferManager.CurrentDownloadSpeedBytesPerSec + mounted.Sum(s => s.DownloadSpeedBytesPerSec);
        FooterSpeedSummary = $"↑ {ByteFormatter.FormatSpeed(up)}   ↓ {ByteFormatter.FormatSpeed(down)}";
    }
}
