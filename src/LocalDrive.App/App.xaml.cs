using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using LocalDrive.App.Services;
using LocalDrive.App.Tray;
using LocalDrive.App.ViewModels;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Accounts;
using LocalDrive.Infrastructure.Backups;
using LocalDrive.Infrastructure.Caching;
using LocalDrive.Infrastructure.Dependencies;
using LocalDrive.Infrastructure.Files;
using LocalDrive.Infrastructure.Logging;
using LocalDrive.Infrastructure.Mounting;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Rclone;
using LocalDrive.Infrastructure.Security;
using LocalDrive.Infrastructure.SystemIntegration;
using LocalDrive.Infrastructure.Transfers;
using LocalDrive.Infrastructure.Updates;
using Microsoft.Extensions.DependencyInjection;

namespace LocalDrive.App;

public partial class App : Application
{
    private ServiceProvider? _serviceProvider;
    private SystemTrayService? _trayService;
    private MainWindow? _mainWindow;
    private Mutex? _singleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private CancellationTokenSource? _showWindowListenerCts;
    private bool _isShuttingDown;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        var customDataDir = TryParseArgValue(e.Args, "--data-dir");
        var instanceKey = string.IsNullOrWhiteSpace(customDataDir)
            ? "LocalDrive_Desktop_SingleInstance_v1"
            : $"LocalDrive_Desktop_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(customDataDir)))).ToLowerInvariant()[..16]}";
        var mutexName = $@"Local\{instanceKey}";
        var showEventName = $@"Local\{instanceKey}_ActivateWindow";

        _singleInstanceMutex = new Mutex(true, mutexName, out bool isNewInstance);
        if (!isNewInstance)
        {
            // Signal the running tray instance to immediately restore and bring its window to the front!
            try
            {
                using var existingEvent = EventWaitHandle.OpenExisting(showEventName);
                existingEvent.Set();
            }
            catch
            {
                MessageBox.Show(
                    "LocalDrive is already running in the Windows system tray (click the ^ arrow near the bottom-right clock and double-click the orange LocalDrive icon).",
                    "LocalDrive Running in System Tray",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            Shutdown(0);
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, showEventName);
        _showWindowListenerCts = new CancellationTokenSource();
        StartSecondInstanceActivationListener(_showWindowEvent, _showWindowListenerCts.Token);

        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            var toasts = _serviceProvider?.GetService<ToastNotificationService>();
            var logger = _serviceProvider?.GetService<IActivityLogger>();
            logger?.Error("UI", "Unhandled application exception", args.Exception);
            toasts?.Error(args.Exception);
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            args.SetObserved();
            var logger = _serviceProvider?.GetService<IActivityLogger>();
            logger?.Error("Background", "Unobserved background task exception", args.Exception);
        };

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex)
            {
                var logger = _serviceProvider?.GetService<IActivityLogger>();
                logger?.Error("AppDomain", "Unhandled domain exception", ex);
            }
        };

        var services = new ServiceCollection();
        ConfigureServices(services, customDataDir, RequestGracefulExitAsync);
        _serviceProvider = services.BuildServiceProvider();

        var settingsService = _serviceProvider.GetRequiredService<ISettingsService>();
        var logger = _serviceProvider.GetRequiredService<IActivityLogger>();
        var mountManager = _serviceProvider.GetRequiredService<IMountManager>();
        var transferManager = _serviceProvider.GetRequiredService<ITransferManager>();
        var backupService = _serviceProvider.GetRequiredService<IBackupService>();
        var mainVm = _serviceProvider.GetRequiredService<MainViewModel>();

        await settingsService.LoadAsync();
        ApplyThemePreference(settingsService.Current.ThemePreference);
        settingsService.SettingsChanged += (_, updated) =>
            Dispatcher.InvokeAsync(() => ApplyThemePreference(updated.ThemePreference));

        logger.Info("Startup", "LocalDrive Windows desktop service started.");

        _mainWindow = new MainWindow(settingsService, RequestGracefulExitAsync)
        {
            DataContext = mainVm
        };
        MainWindow = _mainWindow;

        _trayService = new SystemTrayService(
            mountManager,
            transferManager,
            RestoreAndActivateMainWindow,
            RequestGracefulExitAsync);
        _trayService.Initialize();

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase))
                              || settingsService.Current.StartMinimizedToTray;

        if (!startMinimized)
        {
            _mainWindow.Show();
        }

        await mainVm.InitializeAsync();
        await transferManager.InitializeAndRecoverIncompleteJobsAsync();
        await backupService.InitializeSchedulerAsync();

        if (settingsService.Current.RestoreMountedDrivesOnStartup)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await mountManager.MountAllConfiguredAsync(startupAutoMountOnly: true);
                }
                catch (Exception ex)
                {
                    logger.Warn("Startup", $"Auto-mount startup notice: {ex.Message}");
                }
            });
        }
    }

    public static void ApplyThemePreference(string? themePreference)
    {
        var res = Current?.Resources;
        if (res is null) return;

        static void SetBrushColor(ResourceDictionary dict, string key, string hex)
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            if (dict[key] is SolidColorBrush brush && !brush.IsFrozen)
            {
                brush.Color = color;
            }
            else
            {
                dict[key] = new SolidColorBrush(color);
            }
        }

        switch (themePreference?.Trim())
        {
            case "WarmSand":
                SetBrushColor(res, "MainBgBrush", "#FFFDF9");
                SetBrushColor(res, "SubtleSurfaceBrush", "#FEF7ED");
                SetBrushColor(res, "SecondaryBgBrush", "#FFEDD5");
                SetBrushColor(res, "PrimaryOrangeBrush", "#C2410C");
                SetBrushColor(res, "PrimaryTextBrush", "#1C1917");
                SetBrushColor(res, "SecondaryTextBrush", "#57534E");
                SetBrushColor(res, "BorderBrushStandard", "#E7E5E4");
                break;

            case "HighContrastOrange":
                SetBrushColor(res, "MainBgBrush", "#FFFFFF");
                SetBrushColor(res, "SubtleSurfaceBrush", "#F3F4F6");
                SetBrushColor(res, "SecondaryBgBrush", "#FFEDD5");
                SetBrushColor(res, "PrimaryOrangeBrush", "#9A3412");
                SetBrushColor(res, "PrimaryTextBrush", "#000000");
                SetBrushColor(res, "SecondaryTextBrush", "#374151");
                SetBrushColor(res, "BorderBrushStandard", "#9CA3AF");
                break;

            default:
                SetBrushColor(res, "MainBgBrush", "#FFFFFF");
                SetBrushColor(res, "SubtleSurfaceBrush", "#F9FAFB");
                SetBrushColor(res, "SecondaryBgBrush", "#FFF7ED");
                SetBrushColor(res, "PrimaryOrangeBrush", "#C2410C");
                SetBrushColor(res, "PrimaryTextBrush", "#1F2937");
                SetBrushColor(res, "SecondaryTextBrush", "#6B7280");
                SetBrushColor(res, "BorderBrushStandard", "#E5E7EB");
                break;
        }
    }

    private static string? TryParseArgValue(string[] args, string flagName)
    {
        for (int i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], flagName, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
            if (args[i].StartsWith(flagName + "=", StringComparison.OrdinalIgnoreCase))
            {
                return args[i][(flagName.Length + 1)..].Trim('"');
            }
        }
        return null;
    }

    private static void ConfigureServices(IServiceCollection services, string? customDataDir, Func<Task> requestGracefulExitAsync)
    {
        var paths = new AppPaths(customDataDir);
        var credPrefix = string.IsNullOrWhiteSpace(customDataDir)
            ? "LocalDrive/"
            : $"LocalDriveIsolated_{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(paths.DataRoot))).ToLowerInvariant()[..8]}/";

        services.AddSingleton(paths);
        services.AddSingleton<LocalDriveDatabase>();
        services.AddSingleton<ISecretStore>(sp => new WindowsCredentialStore(sp.GetRequiredService<AppPaths>(), credPrefix));
        services.AddSingleton<ISettingsService, SettingsService>();
        services.AddSingleton<IActivityLogger, ActivityLogger>();
        services.AddSingleton<IStartupRegistrationService, StartupRegistrationService>();

        services.AddSingleton<DependencyManager>();
        services.AddSingleton<IDependencyManager>(sp => sp.GetRequiredService<DependencyManager>());

        services.AddSingleton<RcloneClient>();
        services.AddSingleton<IRcloneClient>(sp => sp.GetRequiredService<RcloneClient>());
        services.AddSingleton<IRcloneRcClient, RcloneRcClient>();

        services.AddSingleton<IAccountService, AccountService>();
        services.AddSingleton<GoogleOAuthCredentialService>();
        services.AddSingleton<IMountManager, MountManager>();
        services.AddSingleton<ICacheManager, CacheManager>();
        services.AddSingleton<ITransferManager, TransferManager>();
        services.AddSingleton<IFileManagerService, FileManagerService>();
        services.AddSingleton<IBackupService, BackupService>();
        services.AddSingleton<IUpdateService, GitHubUpdateService>();

        services.AddSingleton<ModernDialogService>();
        services.AddSingleton<ToastNotificationService>();
        services.AddSingleton(sp => new MainViewModel(
            sp.GetRequiredService<IDependencyManager>(),
            sp.GetRequiredService<IAccountService>(),
            sp.GetRequiredService<IMountManager>(),
            sp.GetRequiredService<ICacheManager>(),
            sp.GetRequiredService<IFileManagerService>(),
            sp.GetRequiredService<ITransferManager>(),
            sp.GetRequiredService<IBackupService>(),
            sp.GetRequiredService<ISettingsService>(),
            sp.GetRequiredService<IStartupRegistrationService>(),
            sp.GetRequiredService<IUpdateService>(),
            sp.GetRequiredService<IRcloneClient>(),
            sp.GetRequiredService<ISecretStore>(),
            sp.GetRequiredService<GoogleOAuthCredentialService>(),
            sp.GetRequiredService<IActivityLogger>(),
            sp.GetRequiredService<ModernDialogService>(),
            sp.GetRequiredService<ToastNotificationService>(),
            requestGracefulExitAsync));
    }

    private void StartSecondInstanceActivationListener(EventWaitHandle waitHandle, CancellationToken ct)
    {
        _ = Task.Run(() =>
        {
            var handles = new WaitHandle[] { waitHandle, ct.WaitHandle };
            while (!ct.IsCancellationRequested)
            {
                int signaled;
                try
                {
                    signaled = WaitHandle.WaitAny(handles);
                }
                catch
                {
                    break;
                }

                if (signaled == 0 && !ct.IsCancellationRequested)
                {
                    Dispatcher.InvokeAsync(RestoreAndActivateMainWindow);
                }
                else
                {
                    break;
                }
            }
        });
    }

    private void RestoreAndActivateMainWindow()
    {
        if (_mainWindow is null) return;
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }
        _mainWindow.Topmost = true;
        _mainWindow.Activate();
        _mainWindow.Topmost = false;
        _mainWindow.Focus();
    }

    private async Task RequestGracefulExitAsync()
    {
        if (_isShuttingDown || _serviceProvider is null) return;

        var mountManager = _serviceProvider.GetRequiredService<IMountManager>();
        var transferManager = _serviceProvider.GetRequiredService<ITransferManager>();
        var backupService = _serviceProvider.GetRequiredService<IBackupService>();
        var dialogs = _serviceProvider.GetRequiredService<ModernDialogService>();
        var logger = _serviceProvider.GetRequiredService<IActivityLogger>();

        // Check for pending VFS cloud uploads and active transfers before shutting down!
        var pendingVfs = await mountManager.GetAllPendingUploadsAsync();
        var activeTransfers = transferManager.GetActiveAndRecentJobs()
            .Count(j => j.Status is TransferStatus.InProgress or TransferStatus.Verifying);

        if (pendingVfs.Count > 0 || activeTransfers > 0)
        {
            RestoreAndActivateMainWindow();
            var exitAnyway = await dialogs.ConfirmAsync(
                "Pending Cloud Uploads in Progress",
                $"LocalDrive currently has {pendingVfs.Count} virtual drive upload(s) and {activeTransfers} active transfer job(s) that have not finished syncing to the cloud.\n\n" +
                "Wait a moment for transfers to complete, or exit anyway (interrupted transfers and dirty VFS cache files are saved locally to recover on next launch).",
                confirmText: "Flush & Exit Anyway",
                cancelText: "Stay Open",
                isDangerous: true);

            if (!exitAnyway)
            {
                return;
            }
        }

        _isShuttingDown = true;
        logger.Info("Shutdown", "Unmounting virtual drives and shutting down LocalDrive cleanly...");

        try
        {
            await backupService.DisposeAsync();
            await transferManager.DisposeAsync();
            await mountManager.DisposeAsync();
        }
        catch
        {
            // Best-effort cleanup during exit
        }

        _trayService?.Dispose();

        if (_mainWindow is not null)
        {
            _mainWindow.IsExplicitExitApproved = true;
            _mainWindow.Close();
        }

        try { _showWindowListenerCts?.Cancel(); } catch { }
        _showWindowListenerCts?.Dispose();
        _showWindowEvent?.Dispose();

        _singleInstanceMutex?.ReleaseMutex();
        _singleInstanceMutex?.Dispose();
        Shutdown(0);
    }
}
