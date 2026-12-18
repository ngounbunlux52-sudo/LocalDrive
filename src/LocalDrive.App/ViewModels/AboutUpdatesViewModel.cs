using System.Diagnostics;
using System.IO;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.App.ViewModels;

public sealed class AboutUpdatesViewModel : ObservableObject
{
    private readonly IUpdateService _updateService;
    private readonly IDependencyManager _dependencyManager;
    private readonly ISettingsService _settingsService;
    private readonly ModernDialogService _dialogs;
    private readonly ToastNotificationService _toasts;
    private readonly Func<Task>? _requestGracefulExitAsync;

    private string _currentVersionText;
    private string _latestVersionText = "Not checked yet";
    private string _updateStatusHeadline = "Click 'Check for Updates' to query GitHub Releases.";
    private string _releaseNotesText = "Release notes will appear here when an update check completes.";
    private bool _isUpdateAvailable;
    private bool _isDownloadingUpdate;
    private double _downloadProgressPercent;
    private string? _verifiedInstallerPath;
    private ReleaseUpdateInfo? _latestReleaseInfo;
    private string _engineVersionsSummary = "Inspecting integrated open-source engines...";
    private string _thirdPartyLicenseSummary;

    public string CurrentVersionText { get => _currentVersionText; private set => SetProperty(ref _currentVersionText, value); }
    public string LatestVersionText { get => _latestVersionText; private set => SetProperty(ref _latestVersionText, value); }
    public string UpdateStatusHeadline { get => _updateStatusHeadline; private set => SetProperty(ref _updateStatusHeadline, value); }
    public string ReleaseNotesText { get => _releaseNotesText; private set => SetProperty(ref _releaseNotesText, value); }
    public bool IsUpdateAvailable { get => _isUpdateAvailable; private set => SetProperty(ref _isUpdateAvailable, value); }
    public bool IsDownloadingUpdate { get => _isDownloadingUpdate; private set => SetProperty(ref _isDownloadingUpdate, value); }
    public double DownloadProgressPercent { get => _downloadProgressPercent; private set => SetProperty(ref _downloadProgressPercent, value); }
    public string EngineVersionsSummary { get => _engineVersionsSummary; private set => SetProperty(ref _engineVersionsSummary, value); }
    public string ThirdPartyLicenseSummary { get => _thirdPartyLicenseSummary; }

    public bool CanInstallVerifiedUpdate => !string.IsNullOrWhiteSpace(_verifiedInstallerPath) && File.Exists(_verifiedInstallerPath);

    public AsyncRelayCommand CheckForUpdatesCommand { get; }
    public AsyncRelayCommand DownloadAndVerifyUpdateCommand { get; }
    public AsyncRelayCommand InstallVerifiedUpdateCommand { get; }
    public RelayCommand OpenGitHubReleasesBrowserCommand { get; }

    public AboutUpdatesViewModel(
        IUpdateService updateService,
        IDependencyManager dependencyManager,
        ISettingsService settingsService,
        ModernDialogService dialogs,
        ToastNotificationService toasts,
        Func<Task>? requestGracefulExitAsync = null)
    {
        _updateService = updateService;
        _dependencyManager = dependencyManager;
        _settingsService = settingsService;
        _dialogs = dialogs;
        _toasts = toasts;
        _requestGracefulExitAsync = requestGracefulExitAsync;

        _currentVersionText = $"v{_updateService.CurrentVersion}";
        _thirdPartyLicenseSummary = BuildThirdPartyNoticesText();

        CheckForUpdatesCommand = new AsyncRelayCommand(CheckUpdatesAsync, onError: ex => _toasts.Error(ex));
        DownloadAndVerifyUpdateCommand = new AsyncRelayCommand(DownloadUpdateAsync, onError: ex => _toasts.Error(ex));
        InstallVerifiedUpdateCommand = new AsyncRelayCommand(InstallUpdateAsync, onError: ex => _toasts.Error(ex));
        OpenGitHubReleasesBrowserCommand = new RelayCommand(() =>
        {
            var repo = string.IsNullOrWhiteSpace(_settingsService.Current.GitHubUpdateRepository)
                ? AppSettings.DefaultGitHubRepository
                : _settingsService.Current.GitHubUpdateRepository.Trim();
            var url = _latestReleaseInfo?.HtmlReleaseUrl ?? $"https://github.com/{repo}/releases";
            Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
        });
    }

    public async Task LoadEngineDetailsAsync()
    {
        var deps = await _dependencyManager.CheckDependenciesAsync();
        EngineVersionsSummary =
            $"• Cloud Storage Engine: {deps.RcloneVersion ?? "Rclone (not found)"} (MIT License — https://rclone.org/)\n" +
            $"• Virtual Filesystem Driver: WinFsp {deps.WinFspVersion ?? "(not installed)"} (GPLv3 + FLOSS Special Exception — https://winfsp.dev/)\n" +
            $"• Desktop Runtime: .NET {Environment.Version} WPF ({deps.OsArchitecture})";
    }

    private async Task CheckUpdatesAsync()
    {
        UpdateStatusHeadline = "Checking GitHub Releases...";
        var info = await _updateService.CheckForUpdatesAsync();
        _latestReleaseInfo = info;
        LatestVersionText = $"v{info.LatestVersion}";
        IsUpdateAvailable = info.IsUpdateAvailable;
        ReleaseNotesText = info.ReleaseNotesMarkdown;

        if (info.IsUpdateAvailable)
        {
            UpdateStatusHeadline = $"New version available: {info.ReleaseTitle} (v{info.LatestVersion})";
            _toasts.Info("Update Available", $"LocalDrive v{info.LatestVersion} is available on GitHub Releases.");
        }
        else
        {
            UpdateStatusHeadline = $"You are running the latest version (v{info.CurrentVersion}).";
            _toasts.Success("Up to Date", $"LocalDrive v{info.CurrentVersion} is up to date.");
        }
    }

    private async Task DownloadUpdateAsync()
    {
        if (_latestReleaseInfo is null || !_latestReleaseInfo.IsUpdateAvailable) return;

        IsDownloadingUpdate = true;
        DownloadProgressPercent = 0;
        try
        {
            var progress = new Progress<double>(pct =>
            {
                Application.Current?.Dispatcher.InvokeAsync(() => DownloadProgressPercent = pct);
            });

            _verifiedInstallerPath = await _updateService.DownloadAndVerifyUpdateAsync(_latestReleaseInfo, progress);
            OnPropertyChanged(nameof(CanInstallVerifiedUpdate));
            UpdateStatusHeadline = $"Verified SHA-256 checksum for v{_latestReleaseInfo.LatestVersion}. Ready to install upon your approval.";
            _toasts.Success("Update Verified", "Installer passed cryptographic SHA-256 verification.");
        }
        finally
        {
            IsDownloadingUpdate = false;
        }
    }

    private async Task InstallUpdateAsync()
    {
        var installerPath = _verifiedInstallerPath;
        if (string.IsNullOrWhiteSpace(installerPath) || !File.Exists(installerPath)) return;

        var approved = await _dialogs.ConfirmAsync(
            "Approve LocalDrive Update Installation",
            "LocalDrive will now:\n" +
            "1. Verify there are no pending cloud uploads.\n" +
            "2. Create a rollback recovery snapshot of your accounts, drive letters, encrypted vault, cache settings, and transfer state.\n" +
            "3. Unmount virtual drives cleanly and launch the verified update installer.\n\n" +
            "Proceed with installing the update?",
            confirmText: "Approve & Install Update",
            cancelText: "Later");

        if (!approved) return;

        await _updateService.LaunchVerifiedInstallerWithRecoveryAsync(installerPath);
        if (_requestGracefulExitAsync is not null)
        {
            await _requestGracefulExitAsync();
        }
        else
        {
            Application.Current?.Shutdown();
        }
    }

    private static string BuildThirdPartyNoticesText() =>
        """
        1. Rclone (https://github.com/rclone/rclone)
           Copyright (C) 2012-2026 Nick Craig-Wood and Rclone Contributors.
           Licensed under the MIT License. Invoked modularly as an unmodified official binary via argument lists and authenticated localhost RC endpoints.

        2. WinFsp — Windows File System Proxy (https://github.com/winfsp/winfsp)
           Copyright (C) Bill Zissimopoulos.
           Licensed under GPLv3 with the WinFsp FLOSS Special Exception. Installed as an unmodified official signed MSI driver package and consumed by Rclone under the FLOSS Exception (LocalDrive is MIT-licensed).

        3. .NET Runtime, WPF, Microsoft.Data.Sqlite, Microsoft.Extensions.DependencyInjection, ProtectedData
           Copyright (c) .NET Foundation and Contributors. Licensed under the MIT License.
        """;
}
