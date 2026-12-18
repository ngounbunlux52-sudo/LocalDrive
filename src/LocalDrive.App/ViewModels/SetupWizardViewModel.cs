using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.App.ViewModels;

public sealed class SetupWizardViewModel : ObservableObject
{
    private readonly IDependencyManager _dependencyManager;
    private readonly ISettingsService _settingsService;
    private readonly ToastNotificationService _toasts;
    private readonly Action _onSetupCompletedNavigateAddAccount;

    private bool _isWizardOpen;
    private DependencyStatus? _status;
    private bool _isInstalling;
    private string _stageTitle = "Checking Windows Virtual Filesystem Dependencies...";
    private string _detailMessage = "Inspecting Rclone cloud engine and WinFsp virtual drive driver...";
    private double _progressPercent;
    private string? _errorMessage;

    public bool IsWizardOpen
    {
        get => _isWizardOpen;
        set => SetProperty(ref _isWizardOpen, value);
    }

    public DependencyStatus? Status
    {
        get => _status;
        private set
        {
            if (SetProperty(ref _status, value))
            {
                OnPropertyChanged(nameof(IsAllReady));
                OnPropertyChanged(nameof(NeedsInstallation));
            }
        }
    }

    public bool IsAllReady => Status?.AllReady == true;
    public bool NeedsInstallation => Status is not null && !Status.AllReady;

    public bool IsInstalling
    {
        get => _isInstalling;
        private set => SetProperty(ref _isInstalling, value);
    }

    public string StageTitle
    {
        get => _stageTitle;
        private set => SetProperty(ref _stageTitle, value);
    }

    public string DetailMessage
    {
        get => _detailMessage;
        private set => SetProperty(ref _detailMessage, value);
    }

    public double ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        private set => SetProperty(ref _errorMessage, value);
    }

    public AsyncRelayCommand RefreshStatusCommand { get; }
    public AsyncRelayCommand InstallMissingCommand { get; }
    public AsyncRelayCommand FinishAndOpenAccountWizardCommand { get; }
    public RelayCommand DismissWizardCommand { get; }

    public SetupWizardViewModel(
        IDependencyManager dependencyManager,
        ISettingsService settingsService,
        ToastNotificationService toasts,
        Action onSetupCompletedNavigateAddAccount)
    {
        _dependencyManager = dependencyManager;
        _settingsService = settingsService;
        _toasts = toasts;
        _onSetupCompletedNavigateAddAccount = onSetupCompletedNavigateAddAccount;

        RefreshStatusCommand = new AsyncRelayCommand(CheckDependenciesAsync, onError: ex => _toasts.Error(ex));
        InstallMissingCommand = new AsyncRelayCommand(InstallDependenciesAsync);
        FinishAndOpenAccountWizardCommand = new AsyncRelayCommand(CompleteSetupAsync);
        DismissWizardCommand = new RelayCommand(() => IsWizardOpen = false);
    }

    public async Task InitializeFirstLaunchCheckAsync()
    {
        await CheckDependenciesAsync();
        if (Status is not null && (!Status.AllReady || !_settingsService.Current.HasCompletedFirstRunSetup))
        {
            IsWizardOpen = !Status.AllReady;
            if (Status.AllReady && !_settingsService.Current.HasCompletedFirstRunSetup)
            {
                _settingsService.Current.HasCompletedFirstRunSetup = true;
                await _settingsService.SaveAsync(_settingsService.Current);
            }
        }
    }

    public async Task CheckDependenciesAsync()
    {
        ErrorMessage = null;
        var res = await _dependencyManager.CheckDependenciesAsync();
        Status = res;
        StageTitle = res.AllReady ? "Dependencies Verified & Ready" : "Required Components Missing";
        DetailMessage = res.SummaryMessage;
        ProgressPercent = res.AllReady ? 100 : 15;
    }

    private async Task InstallDependenciesAsync()
    {
        ErrorMessage = null;
        IsInstalling = true;
        try
        {
            var progress = new Progress<DependencyInstallProgress>(p =>
            {
                Application.Current?.Dispatcher.InvokeAsync(() =>
                {
                    StageTitle = $"Step {p.StepNumber}/{p.TotalSteps}: {p.StageTitle}";
                    DetailMessage = p.DetailMessage;
                    ProgressPercent = p.PercentComplete;
                });
            });

            Status = await _dependencyManager.InstallMissingDependenciesAsync(progress);
            _settingsService.Current.HasCompletedFirstRunSetup = true;
            await _settingsService.SaveAsync(_settingsService.Current);
            _toasts.Success("Setup Complete", "Rclone and WinFsp are verified and ready to mount cloud drives.");
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            _toasts.Error(ex, "Dependency Installation Failed");
            await CheckDependenciesAsync();
        }
        finally
        {
            IsInstalling = false;
        }
    }

    private async Task CompleteSetupAsync()
    {
        _settingsService.Current.HasCompletedFirstRunSetup = true;
        await _settingsService.SaveAsync(_settingsService.Current);
        IsWizardOpen = false;
        _onSetupCompletedNavigateAddAccount();
    }
}
