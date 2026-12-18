using System.IO;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class SettingsViewModel : ObservableObject
{
    private readonly ISettingsService _settingsService;
    private readonly IStartupRegistrationService _startupService;
    private readonly IDependencyManager _dependencyManager;
    private readonly ToastNotificationService _toasts;
    private readonly Action _openDependencySetupWizard;

    private bool _minimizeToTrayOnClose;
    private bool _startMinimizedToTray;
    private bool _launchOnWindowsStartup;
    private bool _restoreMountedDrivesOnStartup;
    private bool _defaultNewDrivesReadOnly;
    private bool _warnOnWritableExplorerDeletes;
    private bool _enableAutomaticUpdateCheck;
    private int _maxConcurrentTransfers;
    private int _globalBandwidthLimitKbps;
    private double _providerTpsLimit;
    private int _maxAutomaticRetries;
    private string _gitHubUpdateRepository = AppSettings.DefaultGitHubRepository;
    private string _customRcloneExecutablePath = string.Empty;
    private string _selectedThemePreference = "ClassicOrange";
    private string _dependencyStatusText = "Checking Rclone and WinFsp...";

    public IReadOnlyList<string> ThemeOptions { get; } = new[] { "ClassicOrange", "WarmSand", "HighContrastOrange" };

    public bool MinimizeToTrayOnClose { get => _minimizeToTrayOnClose; set => SetProperty(ref _minimizeToTrayOnClose, value); }
    public bool StartMinimizedToTray { get => _startMinimizedToTray; set => SetProperty(ref _startMinimizedToTray, value); }
    public bool LaunchOnWindowsStartup { get => _launchOnWindowsStartup; set => SetProperty(ref _launchOnWindowsStartup, value); }
    public bool RestoreMountedDrivesOnStartup { get => _restoreMountedDrivesOnStartup; set => SetProperty(ref _restoreMountedDrivesOnStartup, value); }
    public bool DefaultNewDrivesReadOnly { get => _defaultNewDrivesReadOnly; set => SetProperty(ref _defaultNewDrivesReadOnly, value); }
    public bool WarnOnWritableExplorerDeletes { get => _warnOnWritableExplorerDeletes; set => SetProperty(ref _warnOnWritableExplorerDeletes, value); }
    public bool EnableAutomaticUpdateCheck { get => _enableAutomaticUpdateCheck; set => SetProperty(ref _enableAutomaticUpdateCheck, value); }
    public int MaxConcurrentTransfers { get => _maxConcurrentTransfers; set => SetProperty(ref _maxConcurrentTransfers, Math.Clamp(value, 1, 16)); }
    public int GlobalBandwidthLimitKbps { get => _globalBandwidthLimitKbps; set => SetProperty(ref _globalBandwidthLimitKbps, Math.Max(0, value)); }
    public double ProviderTpsLimit { get => _providerTpsLimit; set => SetProperty(ref _providerTpsLimit, Math.Clamp(value, 1.0, 50.0)); }
    public int MaxAutomaticRetries { get => _maxAutomaticRetries; set => SetProperty(ref _maxAutomaticRetries, Math.Clamp(value, 1, 15)); }
    public string GitHubUpdateRepository { get => _gitHubUpdateRepository; set => SetProperty(ref _gitHubUpdateRepository, value); }
    public string CustomRcloneExecutablePath { get => _customRcloneExecutablePath; set => SetProperty(ref _customRcloneExecutablePath, value); }
    public string SelectedThemePreference { get => _selectedThemePreference; set => SetProperty(ref _selectedThemePreference, value); }
    public string DependencyStatusText { get => _dependencyStatusText; private set => SetProperty(ref _dependencyStatusText, value); }

    public RelayCommand BrowseCustomRcloneCommand { get; }
    public AsyncRelayCommand SaveSettingsCommand { get; }
    public AsyncRelayCommand ReverifyDependenciesCommand { get; }
    public RelayCommand OpenSetupWizardCommand { get; }

    public SettingsViewModel(
        ISettingsService settingsService,
        IStartupRegistrationService startupService,
        IDependencyManager dependencyManager,
        ToastNotificationService toasts,
        Action openDependencySetupWizard)
    {
        _settingsService = settingsService;
        _startupService = startupService;
        _dependencyManager = dependencyManager;
        _toasts = toasts;
        _openDependencySetupWizard = openDependencySetupWizard;

        BrowseCustomRcloneCommand = new RelayCommand(() =>
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select Custom rclone.exe Binary",
                Filter = "Rclone Executable (rclone.exe)|rclone.exe|Executables (*.exe)|*.exe"
            };
            if (dlg.ShowDialog() == true)
            {
                CustomRcloneExecutablePath = dlg.FileName;
            }
        });

        SaveSettingsCommand = new AsyncRelayCommand(SaveAsync, onError: ex => _toasts.Error(ex));
        ReverifyDependenciesCommand = new AsyncRelayCommand(RefreshDependencyDiagnosticsAsync, onError: ex => _toasts.Error(ex));
        OpenSetupWizardCommand = new RelayCommand(_openDependencySetupWizard);
    }

    public async Task LoadAsync()
    {
        var s = _settingsService.Current;
        MinimizeToTrayOnClose = s.MinimizeToTrayOnClose;
        StartMinimizedToTray = s.StartMinimizedToTray;
        LaunchOnWindowsStartup = _startupService.IsRegisteredForStartup();
        RestoreMountedDrivesOnStartup = s.RestoreMountedDrivesOnStartup;
        DefaultNewDrivesReadOnly = s.DefaultNewDrivesReadOnly;
        WarnOnWritableExplorerDeletes = s.WarnOnWritableExplorerDeletes;
        EnableAutomaticUpdateCheck = s.EnableAutomaticUpdateCheck;
        MaxConcurrentTransfers = s.MaxConcurrentTransfers;
        GlobalBandwidthLimitKbps = s.GlobalBandwidthLimitKbps;
        ProviderTpsLimit = s.ProviderTpsLimit;
        MaxAutomaticRetries = s.MaxAutomaticRetries;
        GitHubUpdateRepository = s.GitHubUpdateRepository;
        CustomRcloneExecutablePath = s.CustomRcloneExecutablePath ?? string.Empty;
        SelectedThemePreference = ThemeOptions.Contains(s.ThemePreference) ? s.ThemePreference : "ClassicOrange";

        await RefreshDependencyDiagnosticsAsync();
    }

    private async Task RefreshDependencyDiagnosticsAsync()
    {
        var dep = await _dependencyManager.CheckDependenciesAsync();
        DependencyStatusText = dep.SummaryMessage;
    }

    private async Task SaveAsync()
    {
        var trimmedRclone = CustomRcloneExecutablePath?.Trim();
        if (!string.IsNullOrWhiteSpace(trimmedRclone) && !File.Exists(trimmedRclone))
        {
            _toasts.Warning("Invalid Rclone Path", $"The custom rclone.exe path '{trimmedRclone}' does not exist. Clear the field to use the bundled binary or pick an existing file.");
            return;
        }

        var cur = _settingsService.Current;
        cur.MinimizeToTrayOnClose = MinimizeToTrayOnClose;
        cur.StartMinimizedToTray = StartMinimizedToTray;
        cur.LaunchOnWindowsStartup = LaunchOnWindowsStartup;
        cur.RestoreMountedDrivesOnStartup = RestoreMountedDrivesOnStartup;
        cur.DefaultNewDrivesReadOnly = DefaultNewDrivesReadOnly;
        cur.WarnOnWritableExplorerDeletes = WarnOnWritableExplorerDeletes;
        cur.EnableAutomaticUpdateCheck = EnableAutomaticUpdateCheck;
        cur.MaxConcurrentTransfers = MaxConcurrentTransfers;
        cur.GlobalBandwidthLimitKbps = GlobalBandwidthLimitKbps;
        cur.ProviderTpsLimit = ProviderTpsLimit;
        cur.MaxAutomaticRetries = MaxAutomaticRetries;
        cur.GitHubUpdateRepository = string.IsNullOrWhiteSpace(GitHubUpdateRepository)
            ? AppSettings.DefaultGitHubRepository
            : GitHubUpdateRepository.Trim();
        cur.CustomRcloneExecutablePath = string.IsNullOrWhiteSpace(trimmedRclone)
            ? null
            : trimmedRclone;
        cur.ThemePreference = ThemeOptions.Contains(SelectedThemePreference)
            ? SelectedThemePreference
            : "ClassicOrange";

        await _settingsService.SaveAsync(cur);

        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            _startupService.SetStartupRegistration(LaunchOnWindowsStartup, exePath, StartMinimizedToTray ? "--minimized" : "");
        }

        await RefreshDependencyDiagnosticsAsync();
        _toasts.Success("Preferences Saved", "Updated application, security, startup, and transfer settings.");
    }
}
