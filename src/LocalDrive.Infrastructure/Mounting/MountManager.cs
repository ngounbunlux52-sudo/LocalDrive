using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Rclone;

namespace LocalDrive.Infrastructure.Mounting;

public sealed class MountManager : IMountManager
{
    private sealed class ActiveMountSession
    {
        public required CloudAccount Account { get; init; }
        public required MountConfiguration Config { get; init; }
        public required MountedDriveState State { get; init; }
        public required Process Process { get; init; }
        public required string ResolvedCacheDirectory { get; init; }
        public required int RcPort { get; init; }
        public required string RcUser { get; init; }
        public required string RcPassword { get; init; }
        public required StringBuilder StdErrLog { get; init; }
        public bool IntentionalUnmountRequested { get; set; }
        public long PreviousBytesSample { get; set; }
        public DateTimeOffset PreviousSampleUtc { get; set; } = DateTimeOffset.UtcNow;
    }

    private readonly LocalDriveDatabase _database;
    private readonly RcloneClient _rcloneClient;
    private readonly IRcloneRcClient _rcClient;
    private readonly IAccountService _accountService;
    private readonly IDependencyManager _dependencyManager;
    private readonly ISettingsService _settingsService;
    private readonly IActivityLogger _logger;

    private readonly ConcurrentDictionary<string, ActiveMountSession> _sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, MountedDriveState> _lastKnownStates = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _mountLock = new(1, 1);
    private readonly CancellationTokenSource _monitorCts = new();
    private readonly Task _monitorTask;

    public event EventHandler? MountStatesChanged;

    public MountManager(
        LocalDriveDatabase database,
        RcloneClient rcloneClient,
        IRcloneRcClient rcClient,
        IAccountService accountService,
        IDependencyManager dependencyManager,
        ISettingsService settingsService,
        IActivityLogger logger)
    {
        _database = database;
        _rcloneClient = rcloneClient;
        _rcClient = rcClient;
        _accountService = accountService;
        _dependencyManager = dependencyManager;
        _settingsService = settingsService;
        _logger = logger;

        _monitorTask = Task.Run(() => MonitorMountsLoopAsync(_monitorCts.Token));
    }

    public IReadOnlyList<MountedDriveState> GetActiveStates() =>
        _lastKnownStates.Values
            .OrderBy(s => s.DriveLetter)
            .ToArray();

    public MountedDriveState GetDriveState(string accountId)
    {
        if (_lastKnownStates.TryGetValue(accountId, out var state))
        {
            return state;
        }
        return new MountedDriveState
        {
            AccountId = accountId,
            Status = MountStatus.Unmounted
        };
    }

    public Task<IReadOnlyList<MountConfiguration>> GetConfigurationsAsync(CancellationToken ct = default) =>
        _database.LoadMountConfigsAsync(ct);

    public async Task<MountConfiguration> GetOrCreateConfigurationAsync(CloudAccount account, CancellationToken ct = default)
    {
        var configs = await _database.LoadMountConfigsAsync(ct);
        var existing = configs.FirstOrDefault(c => string.Equals(c.AccountId, account.Id, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            return existing;
        }

        var assignedLetters = configs.Select(c => char.ToUpperInvariant(c.DriveLetter)).ToHashSet();
        var available = DriveLetterValidator.GetAvailableDriveLetters(assignedLetters);
        var chosenLetter = available.Count > 0 ? available[0] : 'Z';

        var settings = _settingsService.Current;
        var created = new MountConfiguration
        {
            AccountId = account.Id,
            DriveLetter = chosenLetter,
            VolumeName = DriveLetterValidator.SanitizeVolumeName(account.DisplayName, "LocalDrive Cloud"),
            CloudRootFolder = account.DefaultRootFolder,
            CacheSizeTargetBytes = settings.DefaultCacheSizeTargetBytes,
            MinFreeDiskSpaceBytes = settings.DefaultMinFreeSpaceBytes,
            IsReadOnly = settings.DefaultNewDrivesReadOnly,
            HasUserConfirmedWriteAccess = !settings.DefaultNewDrivesReadOnly,
            AutoMountOnStartup = false,
            AutoReconnect = true,
            PresentAsNetworkDrive = false
        };

        await _database.UpsertMountConfigAsync(created, ct);
        return created;
    }

    public async Task SaveConfigurationAsync(MountConfiguration config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        config.DriveLetter = char.ToUpperInvariant(config.DriveLetter);
        config.VolumeName = DriveLetterValidator.SanitizeVolumeName(config.VolumeName);

        var otherConfigs = (await _database.LoadMountConfigsAsync(ct))
            .Where(c => !string.Equals(c.AccountId, config.AccountId, StringComparison.OrdinalIgnoreCase))
            .Select(c => char.ToUpperInvariant(c.DriveLetter))
            .ToHashSet();

        if (otherConfigs.Contains(config.DriveLetter))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.DriveLetterInUse,
                "Drive Letter Assigned to Another Account",
                $"Drive letter {config.DriveLetter}: is already assigned to another connected cloud account.",
                "Select a different unused drive letter.");
        }

        await _database.UpsertMountConfigAsync(config, ct);
        MountStatesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task<MountedDriveState> MountAsync(string accountId, CancellationToken ct = default)
    {
        await _mountLock.WaitAsync(ct);
        try
        {
            if (_sessions.TryGetValue(accountId, out var existingSession) &&
                !existingSession.Process.HasExited &&
                existingSession.State.Status == MountStatus.Mounted)
            {
                return existingSession.State;
            }

            var deps = await _dependencyManager.CheckDependenciesAsync(ct);
            if (!deps.IsRcloneInstalled)
            {
                throw new LocalDriveException(
                    LocalDriveErrorCode.RcloneMissing,
                    "Rclone Engine Missing",
                    "Rclone is required to mount cloud storage drives.",
                    "Complete the Dependency Setup Wizard first.");
            }
            if (!deps.IsWinFspInstalled || !deps.IsWinFspDriverHealthy)
            {
                throw new LocalDriveException(
                    LocalDriveErrorCode.WinFspMissing,
                    "WinFsp Virtual Filesystem Driver Missing",
                    "WinFsp must be installed on Windows to mount virtual drive letters in File Explorer.",
                    "Open Dependency Setup to install the official signed WinFsp driver.");
            }

            var account = await _accountService.GetAccountByIdAsync(accountId, ct)
                ?? throw new KeyNotFoundException($"Cloud account '{accountId}' was not found.");
            var config = await GetOrCreateConfigurationAsync(account, ct);

            // Validate drive letter against live Windows physical/network/virtual drives
            var otherMountedLetters = _sessions.Values
                .Where(s => !string.Equals(s.Account.Id, accountId, StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Config.DriveLetter);
            var letterCheck = DriveLetterValidator.Validate(config.DriveLetter.ToString(), null, otherMountedLetters);
            if (!letterCheck.IsValid)
            {
                throw new LocalDriveException(
                     letterCheck.NormalizedLetter is 'A' or 'B' or 'C'
                        ? LocalDriveErrorCode.InvalidDriveLetter
                        : LocalDriveErrorCode.DriveLetterInUse,
                    "Drive Letter Unavailable",
                    letterCheck.ErrorReason ?? $"Drive letter {config.DriveLetter}: cannot be mounted.",
                    "Choose an unused Windows drive letter (such as G:, H:, I:, or M:) in My Cloud Drives.");
            }

            // Validate VFS cache directory and ensure sufficient physical disk space
            var baseCacheDir = !string.IsNullOrWhiteSpace(config.CustomCacheFolder)
                ? config.CustomCacheFolder
                : Path.Combine(_settingsService.Current.GlobalCacheDirectory, account.RcloneRemoteName);

            var activeVirtualLetters = _sessions.Values.Select(s => s.Config.DriveLetter).Append(config.DriveLetter).ToArray();
            var cacheCheck = CachePathValidator.Validate(baseCacheDir, activeVirtualLetters);
            if (!cacheCheck.IsValid || string.IsNullOrWhiteSpace(cacheCheck.NormalizedFullPath))
            {
                throw new LocalDriveException(
                    LocalDriveErrorCode.InvalidCacheDirectory,
                    "Unsafe Cache Directory",
                    cacheCheck.ErrorMessage ?? "Selected cache directory is invalid.",
                    "Choose a cache folder on a local physical SSD or HDD in Cache Management.");
            }

            Directory.CreateDirectory(cacheCheck.NormalizedFullPath);
            VerifyMinimumPhysicalDiskSpace(cacheCheck.NormalizedFullPath);

            await _rcloneClient.EnsureEncryptedConfigInitializedAsync(ct);
            var rcloneExe = _rcloneClient.ResolveExecutablePath();
            var rcPort = AllocateFreeLoopbackPort();
            var rcUser = $"ld_{Guid.NewGuid():N}"[..14];
            var rcPass = Convert.ToHexString(RandomNumberGenerator.GetBytes(20));

            var state = new MountedDriveState
            {
                AccountId = account.Id,
                AccountDisplayName = account.DisplayName,
                DriveLetter = config.DriveLetter,
                VolumeName = config.VolumeName,
                IsReadOnly = config.IsReadOnly,
                PresentAsNetworkDrive = config.PresentAsNetworkDrive,
                Status = MountStatus.Mounting,
                RcPort = rcPort
            };
            _lastKnownStates[account.Id] = state;
            MountStatesChanged?.Invoke(this, EventArgs.Empty);

            var mountArgs = RcloneMountArgumentBuilder.BuildMountArguments(
                account,
                config,
                _rcloneClient.ConfigFilePath,
                cacheCheck.NormalizedFullPath,
                rcPort,
                rcUser,
                rcPass);

            var psi = new ProcessStartInfo
            {
                FileName = rcloneExe,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardErrorEncoding = Encoding.UTF8,
                StandardOutputEncoding = Encoding.UTF8
            };
            foreach (var arg in mountArgs)
            {
                psi.ArgumentList.Add(arg);
            }
            foreach (var envKv in _rcloneClient.GetEncryptedConfigEnvironment())
            {
                psi.Environment[envKv.Key] = envKv.Value;
            }

            var stdErrLog = new StringBuilder();
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.ErrorDataReceived += (_, e) =>
            {
                if (e.Data is not null)
                {
                    lock (stdErrLog)
                    {
                        if (stdErrLog.Length > 16384)
                        {
                            stdErrLog.Remove(0, 8192);
                        }
                        stdErrLog.AppendLine(e.Data);
                    }
                }
            };
            proc.OutputDataReceived += (_, _) => { };

            if (!proc.Start())
            {
                state.Status = MountStatus.Faulted;
                state.LastErrorMessage = "Failed to start Rclone mount process.";
                MountStatesChanged?.Invoke(this, EventArgs.Empty);
                throw new LocalDriveException(
                    LocalDriveErrorCode.StartupFailure,
                    "Mount Process Failed to Start",
                    "Windows could not launch the Rclone virtual filesystem process.",
                    "Verify antivirus settings and Rclone executable integrity in Settings.");
            }

            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();

            var session = new ActiveMountSession
            {
                Account = account,
                Config = config,
                State = state,
                Process = proc,
                ResolvedCacheDirectory = cacheCheck.NormalizedFullPath,
                RcPort = rcPort,
                RcUser = rcUser,
                RcPassword = rcPass,
                StdErrLog = stdErrLog
            };

            // Wait for Windows DriveInfo + localhost RC readiness (up to 18 seconds)
            var driveRoot = config.DriveRootPath;
            var sw = Stopwatch.StartNew();
            bool ready = false;

            try
            {
                while (sw.Elapsed < TimeSpan.FromSeconds(18))
                {
                    ct.ThrowIfCancellationRequested();
                    if (proc.HasExited)
                    {
                        break;
                    }

                    bool driveVisible = Directory.Exists(driveRoot);
                    if (driveVisible)
                    {
                        var vfs = await _rcClient.GetVfsStatsAsync(rcPort, rcUser, rcPass, ct);
                        if (vfs is not null)
                        {
                            ready = true;
                            break;
                        }
                    }

                    await Task.Delay(350, ct);
                }
            }
            catch (OperationCanceledException)
            {
                SafeProcessRunner.TryTerminateProcessTree(proc);
                proc.Dispose();
                state.Status = MountStatus.Unmounted;
                state.LastErrorMessage = "Mount canceled before completion.";
                MountStatesChanged?.Invoke(this, EventArgs.Empty);
                throw;
            }
            catch
            {
                SafeProcessRunner.TryTerminateProcessTree(proc);
                proc.Dispose();
                state.Status = MountStatus.Faulted;
                MountStatesChanged?.Invoke(this, EventArgs.Empty);
                throw;
            }

            if (!ready)
            {
                string errText;
                lock (stdErrLog)
                {
                    errText = stdErrLog.ToString();
                }
                SafeProcessRunner.TryTerminateProcessTree(proc);
                proc.Dispose();

                var classified = ErrorClassifier.ClassifyRawMessage(errText);
                state.Status = MountStatus.Faulted;
                state.LastErrorMessage = $"{classified.Title}: {classified.Explanation}";
                MountStatesChanged?.Invoke(this, EventArgs.Empty);

                _logger.Error("Mount", $"Failed to mount '{account.DisplayName}' on {config.DriveColon} — {state.LastErrorMessage}");
                throw new LocalDriveException(
                    classified.Code == LocalDriveErrorCode.Unknown ? LocalDriveErrorCode.MountProcessCrashed : classified.Code,
                    classified.Title,
                    classified.Explanation,
                    classified.RecoveryAction);
            }

            state.Status = MountStatus.Mounted;
            state.ProcessId = proc.Id;
            state.MountedSinceUtc = DateTimeOffset.UtcNow;
            state.ReconnectAttempts = 0;
            state.LastErrorMessage = null;

            _sessions[account.Id] = session;
            _lastKnownStates[account.Id] = state;

            var modeLabel = config.IsReadOnly ? "Read-Only safe mode" : "Read-Write mode";
            _logger.Success("Mount", $"Mounted '{account.DisplayName}' as Windows virtual drive {config.DriveColon} ({config.VolumeName}) in {modeLabel}.");
            MountStatesChanged?.Invoke(this, EventArgs.Empty);
            return state;
        }
        finally
        {
            _mountLock.Release();
        }
    }

    public async Task UnmountAsync(
        string accountId,
        bool flushPendingUploadsFirst = true,
        bool forceIfOpenFiles = false,
        CancellationToken ct = default)
    {
        if (!_sessions.TryGetValue(accountId, out var session))
        {
            if (_lastKnownStates.TryGetValue(accountId, out var st))
            {
                st.Status = MountStatus.Unmounted;
                MountStatesChanged?.Invoke(this, EventArgs.Empty);
            }
            return;
        }

        if (!session.Process.HasExited)
        {
            var vfs = await _rcClient.GetVfsStatsAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
            bool hasDirtyCacheFiles = HasAnyDirtyVfsMetaFiles(session.ResolvedCacheDirectory);
            int pending = (vfs?.UploadsInProgress ?? 0) + (vfs?.UploadsQueued ?? 0);

            if ((pending > 0 || hasDirtyCacheFiles) && flushPendingUploadsFirst)
            {
                _logger.Info("Mount", $"Flushing pending VFS write-back upload(s) on {session.Config.DriveColon} before unmounting...");
                var flushTimer = Stopwatch.StartNew();
                while (flushTimer.Elapsed < TimeSpan.FromSeconds(25))
                {
                    await _rcClient.ExpediteVfsQueueUploadsAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
                    await Task.Delay(350, ct);
                    vfs = await _rcClient.GetVfsStatsAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
                    pending = (vfs?.UploadsInProgress ?? 0) + (vfs?.UploadsQueued ?? 0);
                    hasDirtyCacheFiles = HasAnyDirtyVfsMetaFiles(session.ResolvedCacheDirectory);
                    if (pending == 0 && !hasDirtyCacheFiles)
                    {
                        break;
                    }
                }

                if ((pending > 0 || hasDirtyCacheFiles) && !forceIfOpenFiles)
                {
                    throw new LocalDriveException(
                        LocalDriveErrorCode.PendingUploadsBlockingUnmount,
                        "Pending Cloud Uploads Still In Progress",
                        $"Drive {session.Config.DriveColon} still has unsynced file(s) uploading to {session.Account.DisplayName}.",
                        "Wait for active uploads to complete so your cloud files are safely stored, or confirm forced unmount (cached files remain protected on disk for next mount).");
                }
            }

            if (vfs is not null && vfs.OpenHandlesInUse > 0 && !forceIfOpenFiles)
            {
                _logger.Warn("Mount", $"Unmounting {session.Config.DriveColon} while {vfs.OpenHandlesInUse} handle(s) are cached/open.");
            }
        }

        session.IntentionalUnmountRequested = true;
        session.State.Status = MountStatus.Unmounting;
        MountStatesChanged?.Invoke(this, EventArgs.Empty);

        if (!session.Process.HasExited)
        {
            await _rcClient.RequestCleanQuitAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
            try
            {
                using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                waitCts.CancelAfter(TimeSpan.FromSeconds(6));
                await session.Process.WaitForExitAsync(waitCts.Token);
            }
            catch (OperationCanceledException)
            {
                if (!forceIfOpenFiles && Directory.Exists(session.Config.DriveRootPath))
                {
                    session.IntentionalUnmountRequested = false;
                    session.State.Status = MountStatus.Mounted;
                    MountStatesChanged?.Invoke(this, EventArgs.Empty);
                    throw new LocalDriveException(
                        LocalDriveErrorCode.UnmountBlockedByOpenFiles,
                        "Files Are Open on Virtual Drive",
                        $"Drive {session.Config.DriveColon} could not unmount cleanly because an application has open files on the drive.",
                        "Close open files or File Explorer tabs on this drive and try unmounting again.");
                }

                SafeProcessRunner.TryTerminateProcessTree(session.Process);
            }
        }

        _sessions.TryRemove(accountId, out _);
        session.Process.Dispose();

        session.State.Status = MountStatus.Unmounted;
        session.State.ProcessId = null;
        session.State.RcPort = null;
        session.State.UploadSpeedBytesPerSec = 0;
        session.State.DownloadSpeedBytesPerSec = 0;
        session.State.CombinedSpeedBytesPerSec = 0;
        session.State.PendingUploads = Array.Empty<PendingVfsUploadItem>();
        session.State.UploadsInProgress = 0;
        session.State.UploadsQueued = 0;

        _logger.Info("Mount", $"Unmounted virtual drive {session.Config.DriveColon} ({session.Account.DisplayName}) safely.");
        MountStatesChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task MountAllConfiguredAsync(bool startupAutoMountOnly = false, CancellationToken ct = default)
    {
        var accounts = await _accountService.GetAccountsAsync(ct);
        var configs = await _database.LoadMountConfigsAsync(ct);
        var configMap = configs.ToDictionary(c => c.AccountId, StringComparer.OrdinalIgnoreCase);

        foreach (var account in accounts)
        {
            if (startupAutoMountOnly)
            {
                if (!configMap.TryGetValue(account.Id, out var cfg) || !cfg.AutoMountOnStartup)
                {
                    continue;
                }
            }

            try
            {
                await MountAsync(account.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.Error("Mount", $"Auto-mount failed for '{account.DisplayName}'", ex);
            }
        }
    }

    public async Task UnmountAllAsync(bool flushPendingUploadsFirst = true, CancellationToken ct = default)
    {
        var activeIds = _sessions.Keys.ToArray();
        foreach (var id in activeIds)
        {
            await UnmountAsync(id, flushPendingUploadsFirst, forceIfOpenFiles: true, ct);
        }
    }

    public async Task<IReadOnlyList<PendingVfsUploadItem>> GetAllPendingUploadsAsync(CancellationToken ct = default)
    {
        var all = new List<PendingVfsUploadItem>();
        foreach (var session in _sessions.Values)
        {
            if (session.Process.HasExited) continue;
            var queue = await _rcClient.GetVfsUploadQueueAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
            all.AddRange(queue);
        }
        return all;
    }

    private async Task MonitorMountsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            bool anyChanged = false;
            foreach (var kv in _sessions.ToArray())
            {
                var session = kv.Value;
                if (session.IntentionalUnmountRequested)
                {
                    continue;
                }

                if (session.Process.HasExited)
                {
                    anyChanged = true;
                    _sessions.TryRemove(kv.Key, out _);
                    string errText;
                    lock (session.StdErrLog)
                    {
                        errText = session.StdErrLog.ToString();
                    }
                    session.Process.Dispose();

                    var classified = ErrorClassifier.ClassifyRawMessage(errText);
                    _logger.Warn("Mount", $"Virtual drive {session.Config.DriveColon} ({session.Account.DisplayName}) disconnected unexpectedly: {classified.Title}");

                    if (session.Config.AutoReconnect && session.State.ReconnectAttempts < 5)
                    {
                        session.State.ReconnectAttempts++;
                        session.State.Status = MountStatus.Reconnecting;
                        session.State.LastErrorMessage = $"Reconnecting (attempt {session.State.ReconnectAttempts}/5)...";
                        MountStatesChanged?.Invoke(this, EventArgs.Empty);

                        var attemptNumber = session.State.ReconnectAttempts;
                        _ = Task.Run(async () =>
                        {
                            var delaySec = Math.Min(30, (int)Math.Pow(2, attemptNumber));
                            try
                            {
                                await Task.Delay(TimeSpan.FromSeconds(delaySec), ct);
                                await MountAsync(session.Account.Id, ct);
                            }
                            catch (Exception ex) when (!ct.IsCancellationRequested)
                            {
                                var current = _lastKnownStates.TryGetValue(session.Account.Id, out var latest)
                                    ? latest
                                    : session.State;
                                current.ReconnectAttempts = attemptNumber;
                                current.Status = MountStatus.Faulted;
                                current.LastErrorMessage = ex.Message;
                                _lastKnownStates[session.Account.Id] = current;
                                MountStatesChanged?.Invoke(this, EventArgs.Empty);
                            }
                        }, ct);
                    }
                    else
                    {
                        session.State.Status = MountStatus.Faulted;
                        session.State.LastErrorMessage = $"{classified.Title}: {classified.Explanation}";
                    }
                    continue;
                }

                // Poll RC stats on localhost
                var core = await _rcClient.GetCoreStatsAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
                var vfs = await _rcClient.GetVfsStatsAsync(session.RcPort, session.RcUser, session.RcPassword, ct);

                if (core is not null)
                {
                    session.State.CombinedSpeedBytesPerSec = core.SpeedBytesPerSec;
                    session.State.SessionBytesTransferred = core.TotalBytesTransferred;
                    bool uploading = vfs is not null && vfs.UploadsInProgress > 0;
                    session.State.UploadSpeedBytesPerSec = uploading ? core.SpeedBytesPerSec : 0;
                    session.State.DownloadSpeedBytesPerSec = uploading ? 0 : core.SpeedBytesPerSec;
                    anyChanged = true;
                }

                if (vfs is not null)
                {
                    session.State.VfsDiskCacheBytesUsed = vfs.DiskCacheBytesUsed;
                    session.State.VfsCachedFileCount = vfs.CachedFiles;
                    session.State.UploadsInProgress = vfs.UploadsInProgress;
                    session.State.UploadsQueued = vfs.UploadsQueued;
                    session.State.OpenHandlesInUse = vfs.OpenHandlesInUse;
                    if (vfs.UploadsInProgress + vfs.UploadsQueued > 0)
                    {
                        session.State.PendingUploads = await _rcClient.GetVfsUploadQueueAsync(session.RcPort, session.RcUser, session.RcPassword, ct);
                    }
                    else if (session.State.PendingUploads.Count > 0)
                    {
                        session.State.PendingUploads = Array.Empty<PendingVfsUploadItem>();
                    }
                    anyChanged = true;
                }
            }

            if (anyChanged)
            {
                MountStatesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private static void VerifyMinimumPhysicalDiskSpace(string cacheDir)
    {
        var root = Path.GetPathRoot(cacheDir);
        if (string.IsNullOrWhiteSpace(root)) return;

        var drive = new DriveInfo(root);
        const long hardMinimumBytes = 256L * 1024 * 1024; // 256 MB hard safety floor
        if (drive.IsReady && drive.AvailableFreeSpace < hardMinimumBytes)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.InsufficientLocalDiskSpace,
                "Critically Low Physical Disk Space",
                $"Physical drive {root} has only {ByteFormatter.FormatBytes(drive.AvailableFreeSpace)} free. At least 256 MB is required to safely initialize VFS streaming metadata.",
                "Free up space on your local disk or move the LocalDrive cache folder to another physical disk in Cache Management.");
        }
    }

    private static bool HasAnyDirtyVfsMetaFiles(string cacheDirectory)
    {
        try
        {
            var metaDir = Path.Combine(cacheDirectory, "vfsMeta");
            if (!Directory.Exists(metaDir))
            {
                return false;
            }

            foreach (var metaFile in Directory.EnumerateFiles(metaDir, "*", SearchOption.AllDirectories))
            {
                if (LocalDrive.Infrastructure.Caching.CacheManager.IsMetaMarkedDirty(metaFile))
                {
                    return true;
                }
            }
            return false;
        }
        catch
        {
            return false;
        }
    }

    private static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        _monitorCts.Cancel();
        try
        {
            await _monitorTask;
        }
        catch
        {
            // Ignore shutdown cancellation
        }

        await UnmountAllAsync(flushPendingUploadsFirst: true);
        _monitorCts.Dispose();
        _mountLock.Dispose();
    }
}
