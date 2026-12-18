using System.Text.Json;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.Infrastructure.Persistence;

public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    private readonly AppPaths _paths;
    private readonly SemaphoreSlim _lock = new(1, 1);

    public AppSettings Current { get; private set; }
    public event EventHandler<AppSettings>? SettingsChanged;

    public SettingsService(AppPaths paths)
    {
        _paths = paths;
        Current = CreateDefaults();
    }

    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            if (!File.Exists(_paths.SettingsFilePath))
            {
                Current = CreateDefaults();
                await SaveInternalAsync(Current, ct);
                return Current;
            }

            var json = await File.ReadAllTextAsync(_paths.SettingsFilePath, ct);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOpts) ?? CreateDefaults();
            if (string.IsNullOrWhiteSpace(loaded.GlobalCacheDirectory))
            {
                loaded.GlobalCacheDirectory = _paths.DefaultCacheDirectory;
            }
            if (string.IsNullOrWhiteSpace(loaded.GitHubUpdateRepository) ||
                string.Equals(loaded.GitHubUpdateRepository.Trim(), "localdrive-app/LocalDrive", StringComparison.OrdinalIgnoreCase))
            {
                loaded.GitHubUpdateRepository = AppSettings.DefaultGitHubRepository;
            }
            Directory.CreateDirectory(loaded.GlobalCacheDirectory);
            Current = loaded;
            return Current;
        }
        catch
        {
            Current = CreateDefaults();
            return Current;
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        await _lock.WaitAsync(ct);
        try
        {
            if (string.IsNullOrWhiteSpace(settings.GlobalCacheDirectory))
            {
                settings.GlobalCacheDirectory = _paths.DefaultCacheDirectory;
            }
            Directory.CreateDirectory(settings.GlobalCacheDirectory);
            await SaveInternalAsync(settings, ct);
            Current = settings;
        }
        finally
        {
            _lock.Release();
        }

        SettingsChanged?.Invoke(this, Current);
    }

    private async Task SaveInternalAsync(AppSettings settings, CancellationToken ct)
    {
        var tempPath = _paths.SettingsFilePath + ".tmp";
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        await File.WriteAllTextAsync(tempPath, json, ct);
        File.Move(tempPath, _paths.SettingsFilePath, overwrite: true);
    }

    private AppSettings CreateDefaults() => new()
    {
        GlobalCacheDirectory = _paths.DefaultCacheDirectory,
        DefaultCacheSizeTargetBytes = 2L * 1024 * 1024 * 1024,
        DefaultMinFreeSpaceBytes = 10L * 1024 * 1024 * 1024,
        MaxConcurrentTransfers = 4,
        GlobalBandwidthLimitKbps = 0,
        ProviderTpsLimit = 8.0,
        MaxAutomaticRetries = 5,
        MinimizeToTrayOnClose = true,
        StartMinimizedToTray = false,
        LaunchOnWindowsStartup = false,
        RestoreMountedDrivesOnStartup = true,
        DefaultNewDrivesReadOnly = true,
        WarnOnWritableExplorerDeletes = true,
        EnableAutomaticUpdateCheck = true
    };
}
