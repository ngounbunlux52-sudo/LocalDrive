using System.Security.Cryptography;
using System.Text.Json;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Dependencies;
using LocalDrive.Infrastructure.Persistence;

namespace LocalDrive.Infrastructure.Rclone;

public sealed class RcloneClient : IRcloneClient
{
    public const string ConfigPasswordSecretKey = "RcloneConfigMasterPassword";

    /// <summary>Internal (non-rclone) parameter: explicitly allow rclone's built-in shared OAuth client.</summary>
    public const string AllowSharedClientIdParameter = "_allow_shared_client_id";

    // Only one interactive OAuth sign-in can run at a time (rclone always uses callback port 53682).
    private static readonly SemaphoreSlim InteractiveOAuthGate = new(1, 1);

    private readonly AppPaths _paths;
    private readonly ISecretStore _secretStore;
    private readonly DependencyManager _dependencyManager;
    private readonly IActivityLogger _logger;
    private readonly SemaphoreSlim _configInitLock = new(1, 1);
    private bool _configInitialized;

    public RcloneClient(
        AppPaths paths,
        ISecretStore secretStore,
        DependencyManager dependencyManager,
        IActivityLogger logger)
    {
        _paths = paths;
        _secretStore = secretStore;
        _dependencyManager = dependencyManager;
        _logger = logger;
    }

    public string ResolveExecutablePath()
    {
        var resolved = _dependencyManager.LocateRcloneExecutable();
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.RcloneMissing,
                "Rclone Executable Missing",
                "Rclone (rclone.exe) is not installed or could not be found.",
                "Run the Dependency Setup Wizard or click 'Repair Dependencies' in Settings to download and verify the official Rclone release.");
        }
        return resolved;
    }

    public async Task<string?> GetVersionAsync(CancellationToken ct = default)
    {
        var exe = ResolveExecutablePath();
        var res = await SafeProcessRunner.RunAsync(exe, new[] { "version" }, ct: ct);
        if (!res.IsSuccess) return null;
        return res.StandardOutput
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Trim();
    }

    public async Task EnsureEncryptedConfigInitializedAsync(CancellationToken ct = default)
    {
        if (_configInitialized && File.Exists(_paths.RcloneConfigPath))
        {
            return;
        }

        await _configInitLock.WaitAsync(ct);
        try
        {
            var password = GetOrCreateConfigMasterPassword();
            Directory.CreateDirectory(Path.GetDirectoryName(_paths.RcloneConfigPath)!);

            bool alreadyEncrypted = false;
            if (File.Exists(_paths.RcloneConfigPath))
            {
                var content = await File.ReadAllTextAsync(_paths.RcloneConfigPath, ct);
                alreadyEncrypted = content.Contains("RCLONE_ENCRYPT_V0:", StringComparison.Ordinal);
            }
            else
            {
                await File.WriteAllTextAsync(_paths.RcloneConfigPath, "# LocalDrive configuration\n", ct);
            }

            if (!alreadyEncrypted)
            {
                var exe = ResolveExecutablePath();
                var env = new Dictionary<string, string>
                {
                    ["LD_BOOTSTRAP_PASS"] = password
                };
                var args = new[]
                {
                    "config", "encryption", "set",
                    "--config", _paths.RcloneConfigPath,
                    "--password-command", "cmd /c echo %LD_BOOTSTRAP_PASS%"
                };

                var res = await SafeProcessRunner.RunAsync(exe, args, env, ct: ct);
                if (!res.IsSuccess)
                {
                    throw new LocalDriveException(
                        LocalDriveErrorCode.StartupFailure,
                        "Failed to Encrypt Rclone Configuration",
                        $"Could not enable native Rclone configuration encryption: {res.StandardError.Trim()}",
                        "Verify local write permissions in %LOCALAPPDATA%\\LocalDrive and retry.");
                }
                _logger.Info("Security", "Initialized encrypted Rclone configuration vault protected by Windows DPAPI & Credential Manager.");
            }

            _configInitialized = true;
        }
        finally
        {
            _configInitLock.Release();
        }
    }

    public IReadOnlyDictionary<string, string> GetEncryptedConfigEnvironment()
    {
        var password = GetOrCreateConfigMasterPassword();
        return new Dictionary<string, string>
        {
            ["RCLONE_CONFIG_PASS"] = password
        };
    }

    public string ConfigFilePath => _paths.RcloneConfigPath;

    public async Task CreateOrUpdateRemoteAsync(
        string remoteName,
        string backendType,
        IReadOnlyDictionary<string, string> parameters,
        bool triggerInteractiveOAuth = false,
        bool autoOpenBrowser = true,
        Action<string>? onOAuthSignInUrlReady = null,
        CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var env = GetEncryptedConfigEnvironment();

        var existing = await ListConfiguredRemotesAsync(ct);
        var cleanName = remoteName.Trim().TrimEnd(':');
        bool exists = existing.Any(r => string.Equals(r.TrimEnd(':'), cleanName, StringComparison.OrdinalIgnoreCase));

        var args = new List<string>
        {
            "config",
            exists ? "update" : "create",
            cleanName
        };

        if (!exists)
        {
            args.Add(backendType);
        }

        string? preferredDriveTypeHint = null;
        bool hasExplicitToken = false;
        bool allowSharedClientId = false;
        foreach (var kv in parameters)
        {
            if (string.Equals(kv.Key, "_preferred_onedrive_kind", StringComparison.OrdinalIgnoreCase))
            {
                preferredDriveTypeHint = kv.Value;
                continue;
            }
            if (string.Equals(kv.Key, AllowSharedClientIdParameter, StringComparison.OrdinalIgnoreCase))
            {
                allowSharedClientId = string.Equals(kv.Value, "true", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (kv.Key.StartsWith('_'))
            {
                continue; // LocalDrive-internal hints are never passed to rclone
            }
            if (string.Equals(kv.Key, "token", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kv.Value))
            {
                hasExplicitToken = true;
            }
            if (!string.IsNullOrWhiteSpace(kv.Value))
            {
                args.Add(kv.Key);
                args.Add(kv.Value);
            }
        }

        args.Add("--config");
        args.Add(_paths.RcloneConfigPath);
        args.Add("--non-interactive");
        args.Add("--obscure");

        bool interactive = triggerInteractiveOAuth && !hasExplicitToken;
        if (interactive && !await InteractiveOAuthGate.WaitAsync(0, ct))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.AuthenticationAlreadyInProgress,
                "A Sign-In Is Already In Progress",
                "LocalDrive is already waiting for another browser sign-in to finish.",
                "Complete or cancel the current sign-in, then try again.");
        }

        try
        {
            var relay = new OAuthUrlRelay(onOAuthSignInUrlReady, autoOpenBrowser, _logger, ct);

            var res = await SafeProcessRunner.RunAsync(exe, args, env, onStdErrLine: relay.OnStdErrLine, ct: ct);
            if (!res.IsSuccess)
            {
                ThrowClassified(res.StandardError, LocalDriveErrorCode.AuthenticationFailed, "Failed to configure cloud remote.");
            }

            await DriveConfigStateMachineAsync(
                exe,
                env,
                cleanName,
                backendType,
                preferredDriveTypeHint,
                hasExplicitToken,
                allowSharedClientId,
                relay,
                res.StandardOutput,
                ct);
        }
        finally
        {
            if (interactive)
            {
                InteractiveOAuthGate.Release();
            }
        }
    }

    public async Task ReauthorizeRemoteInteractiveAsync(
        string remoteName,
        bool autoOpenBrowser = true,
        Action<string>? onOAuthSignInUrlReady = null,
        CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var env = GetEncryptedConfigEnvironment();
        var cleanName = remoteName.Trim().TrimEnd(':');

        var args = new List<string>
        {
            "config", "reconnect", $"{cleanName}:",
            "--config", _paths.RcloneConfigPath,
            "--non-interactive"
        };

        if (!await InteractiveOAuthGate.WaitAsync(0, ct))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.AuthenticationAlreadyInProgress,
                "A Sign-In Is Already In Progress",
                "LocalDrive is already waiting for another browser sign-in to finish.",
                "Complete or cancel the current sign-in, then try again.");
        }

        try
        {
            var relay = new OAuthUrlRelay(onOAuthSignInUrlReady, autoOpenBrowser, _logger, ct);
            var res = await SafeProcessRunner.RunAsync(exe, args, env, onStdErrLine: relay.OnStdErrLine, ct: ct);
            if (!res.IsSuccess)
            {
                ThrowClassified(res.StandardError, LocalDriveErrorCode.AuthenticationFailed, "Browser OAuth reauthentication failed.");
            }

            // Reconnecting keeps the OAuth client already stored for this remote; when a remote was created with
            // rclone's shared client, rclone asks to keep using it, which is the same client rather than a substitution.
            await DriveConfigStateMachineAsync(
                exe,
                env,
                cleanName,
                fallbackBackendType: string.Empty,
                preferredDriveTypeHint: null,
                hasExplicitToken: false,
                allowSharedClientId: true,
                relay: relay,
                initialJsonOutput: res.StandardOutput,
                ct: ct);
        }
        finally
        {
            InteractiveOAuthGate.Release();
        }
    }

    private async Task DriveConfigStateMachineAsync(
        string exe,
        IReadOnlyDictionary<string, string> env,
        string remoteName,
        string fallbackBackendType,
        string? preferredDriveTypeHint,
        bool hasExplicitToken,
        bool allowSharedClientId,
        OAuthUrlRelay relay,
        string initialJsonOutput,
        CancellationToken ct)
    {
        var currentJson = initialJsonOutput?.Trim() ?? string.Empty;
        for (int step = 0; step < 18; step++)
        {
            if (string.IsNullOrWhiteSpace(currentJson) || !currentJson.StartsWith('{'))
            {
                return;
            }

            using var doc = JsonDocument.Parse(currentJson);
            var root = doc.RootElement;

            if (root.TryGetProperty("Error", out var errProp))
            {
                var errStr = errProp.GetString();
                if (!string.IsNullOrWhiteSpace(errStr))
                {
                    ThrowClassified(errStr, LocalDriveErrorCode.AuthenticationFailed, "Cloud provider configuration error.");
                }
            }

            var state = root.TryGetProperty("State", out var stateProp) ? stateProp.GetString() : null;
            if (string.IsNullOrWhiteSpace(state))
            {
                return; // Completed!
            }

            string answer;
            var optName = root.TryGetProperty("Option", out var optEl) && optEl.ValueKind == JsonValueKind.Object && optEl.TryGetProperty("Name", out var np)
                ? (np.GetString() ?? string.Empty)
                : string.Empty;

            if (string.Equals(optName, "config_token", StringComparison.OrdinalIgnoreCase))
            {
                var helpText = optEl.TryGetProperty("Help", out var hp) ? hp.GetString() : null;
                answer = await RunRcloneAuthorizeAndCaptureUrlAsync(
                    exe,
                    env,
                    helpText,
                    fallbackBackendType,
                    relay,
                    ct);
            }
            else
            {
                answer = ResolveStateQuestionAnswer(root, preferredDriveTypeHint, hasExplicitToken, allowSharedClientId);
            }

            var continueArgs = new[]
            {
                "config", "update", remoteName,
                "--config", _paths.RcloneConfigPath,
                "--non-interactive",
                "--continue",
                "--state", state,
                "--result", answer
            };

            var nextRes = await SafeProcessRunner.RunAsync(exe, continueArgs, env, onStdErrLine: relay.OnStdErrLine, ct: ct);
            if (!nextRes.IsSuccess)
            {
                ThrowClassified(nextRes.StandardError, LocalDriveErrorCode.AuthenticationFailed, "OAuth sign-in flow was interrupted or denied.");
            }

            currentJson = nextRes.StandardOutput.Trim();
        }
    }

    private async Task<string> RunRcloneAuthorizeAndCaptureUrlAsync(
        string exe,
        IReadOnlyDictionary<string, string> env,
        string? optionHelpText,
        string fallbackBackendType,
        OAuthUrlRelay relay,
        CancellationToken ct)
    {
        if (!OAuthHelper.TryExtractRcloneAuthorizeCommandArgs(optionHelpText, out var backend, out var base64Blob))
        {
            backend = fallbackBackendType;
        }

        if (string.IsNullOrWhiteSpace(backend))
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.AuthenticationFailed,
                "Could Not Determine OAuth Provider",
                "Rclone requested remote token authorization without specifying a backend name.",
                "Retry signing in or paste a pre-authorized token manually.");
        }

        await OAuthCallbackPortGuard.EnsureAvailableAsync(exe, msg => _logger.Warn("Accounts", msg), ct);

        // LocalDrive opens the browser itself (after adding Google's account picker), so rclone must not.
        var authArgs = new List<string> { "authorize", backend };
        var authEnv = new Dictionary<string, string>(env);
        if (!string.IsNullOrWhiteSpace(base64Blob))
        {
            // Keep the client secret off the long-running process command line: pass it via rclone's env-var config instead.
            var strippedBlob = OAuthHelper.StripClientCredentialsFromAuthorizeBlob(base64Blob, out var blobClientId, out var blobClientSecret);
            var envPrefix = $"RCLONE_{backend.Trim().ToUpperInvariant()}_";
            if (!string.IsNullOrWhiteSpace(blobClientId)) authEnv[envPrefix + "CLIENT_ID"] = blobClientId;
            if (!string.IsNullOrWhiteSpace(blobClientSecret)) authEnv[envPrefix + "CLIENT_SECRET"] = blobClientSecret;
            authArgs.Add(strippedBlob);
        }
        authArgs.Add("--auth-no-open-browser");

        using var authTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        authTimeoutCts.CancelAfter(TimeSpan.FromMinutes(4));

        RcloneCommandResult authRes;
        try
        {
            authRes = await SafeProcessRunner.RunAsync(exe, authArgs, authEnv, onStdErrLine: relay.OnStdErrLine, ct: authTimeoutCts.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && authTimeoutCts.IsCancellationRequested)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.AuthenticationTimedOut,
                "Browser Sign-In Timed Out",
                "No OAuth callback was received from your browser within 4 minutes. Google may have displayed an error page (such as 403 org_internal or access_denied) that does not redirect back to LocalDrive.",
                "Inspect the browser tab for any Google error code, fix the OAuth setting shown in the Troubleshooting Guide, and click Retry Sign-In.");
        }

        if (!authRes.IsSuccess)
        {
            ThrowClassified(authRes.StandardError, LocalDriveErrorCode.AuthenticationFailed, "OAuth sign-in did not complete.");
        }

        var tokenBlob = OAuthHelper.ExtractAuthorizeOutputBlob(authRes.StandardOutput);
        if (string.IsNullOrWhiteSpace(tokenBlob))
        {
            ThrowClassified(authRes.StandardError, LocalDriveErrorCode.AuthenticationFailed, "Rclone authorize did not return an OAuth token.");
        }

        return tokenBlob;
    }

    private static string ResolveStateQuestionAnswer(
        JsonElement root,
        string? preferredDriveTypeHint,
        bool hasExplicitToken,
        bool allowSharedClientId)
    {
        if (!root.TryGetProperty("Option", out var opt) || opt.ValueKind != JsonValueKind.Object)
        {
            return "true";
        }

        var optName = opt.TryGetProperty("Name", out var n) ? (n.GetString() ?? string.Empty) : string.Empty;

        // Rclone asks this when no client_id was supplied. Answering "true" silently switches to rclone's shared
        // OAuth client, so it is only allowed when the user explicitly opted in.
        if (string.Equals(optName, "config_shared_client_id", StringComparison.OrdinalIgnoreCase))
        {
            if (allowSharedClientId)
            {
                return "true";
            }

            throw new LocalDriveException(
                LocalDriveErrorCode.InvalidOAuthCredentials,
                "Your Own OAuth Client Is Required",
                "No OAuth Client ID was provided, and LocalDrive will not silently fall back to rclone's shared OAuth client.",
                "Import your Google 'Desktop app' credentials JSON in Add Account, or explicitly enable 'Use rclone's shared OAuth client' under Advanced Options.");
        }

        if (string.Equals(optName, "config_refresh_token", StringComparison.OrdinalIgnoreCase))
        {
            return hasExplicitToken ? "false" : "true";
        }

        // Route OAuth through `config_is_local = false` -> `rclone authorize` so LocalDrive always receives the
        // sign-in URL, controls which browser opens, and can cancel the helper cleanly.
        if (string.Equals(optName, "config_is_local", StringComparison.OrdinalIgnoreCase))
        {
            return "false";
        }

        if (string.Equals(optName, "config_team_drive", StringComparison.OrdinalIgnoreCase))
        {
            return "false";
        }

        if (string.Equals(optName, "config_type", StringComparison.OrdinalIgnoreCase))
        {
            return "onedrive";
        }

        // Smart selection for Microsoft OneDrive Personal vs Business drive ID
        if (string.Equals(optName, "config_driveid", StringComparison.OrdinalIgnoreCase) &&
            opt.TryGetProperty("Examples", out var examples) &&
            examples.ValueKind == JsonValueKind.Array)
        {
            string? fallbackFirst = null;
            foreach (var ex in examples.EnumerateArray())
            {
                var val = ex.TryGetProperty("Value", out var vp) ? vp.GetString() : null;
                var help = ex.TryGetProperty("Help", out var hp) ? (hp.GetString() ?? string.Empty) : string.Empty;
                if (string.IsNullOrWhiteSpace(val)) continue;
                fallbackFirst ??= val;

                if (!string.IsNullOrWhiteSpace(preferredDriveTypeHint) &&
                    help.Contains(preferredDriveTypeHint, StringComparison.OrdinalIgnoreCase))
                {
                    return val;
                }
            }
            if (!string.IsNullOrWhiteSpace(fallbackFirst))
            {
                return fallbackFirst;
            }
        }

        if (opt.TryGetProperty("Default", out var defProp))
        {
            return defProp.ValueKind switch
            {
                JsonValueKind.True => "true",
                JsonValueKind.False => "false",
                JsonValueKind.Number => defProp.GetRawText(),
                JsonValueKind.String => defProp.GetString() ?? string.Empty,
                _ => string.Empty
            };
        }

        if (opt.TryGetProperty("Examples", out var exArr) && exArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var ex in exArr.EnumerateArray())
            {
                if (ex.TryGetProperty("Value", out var vp))
                {
                    var s = vp.GetString();
                    if (!string.IsNullOrEmpty(s)) return s;
                }
            }
        }

        return string.Empty;
    }

    public async Task DeleteRemoteAsync(string remoteName, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var cleanName = remoteName.Trim().TrimEnd(':');
        var args = new[]
        {
            "config", "delete", cleanName,
            "--config", _paths.RcloneConfigPath
        };
        await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
    }

    public async Task<IReadOnlyList<string>> ListConfiguredRemotesAsync(CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new[]
        {
            "listremotes",
            "--config", _paths.RcloneConfigPath
        };
        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess) return Array.Empty<string>();

        return res.StandardOutput
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim().TrimEnd(':'))
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
    }

    public async Task<StorageQuotaInfo> GetAboutQuotaAsync(string remoteSpec, string quotaGroupHint, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new[]
        {
            "about", remoteSpec,
            "--json",
            "--config", _paths.RcloneConfigPath
        };

        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput))
        {
            return StorageQuotaInfo.Unavailable(quotaGroupHint);
        }

        try
        {
            using var doc = JsonDocument.Parse(res.StandardOutput);
            var root = doc.RootElement;
            long? total = TryGetLong(root, "total");
            long? used = TryGetLong(root, "used");
            long? free = TryGetLong(root, "free");
            long? trashed = TryGetLong(root, "trashed");
            long? other = TryGetLong(root, "other");

            if (total is null && used is null && free is null)
            {
                return StorageQuotaInfo.Unavailable(quotaGroupHint);
            }

            if (free is null && total is not null && used is not null)
            {
                free = Math.Max(0, total.Value - used.Value);
            }

            var dedupKey = !string.IsNullOrWhiteSpace(quotaGroupHint)
                ? quotaGroupHint
                : $"quota:{total ?? -1}:{used ?? -1}:{trashed ?? -1}";

            return new StorageQuotaInfo
            {
                IsAvailable = true,
                TotalBytes = total,
                UsedBytes = used,
                FreeBytes = free,
                TrashedBytes = trashed,
                OtherBytes = other,
                QuotaDeduplicationKey = dedupKey,
                RetrievedUtc = DateTimeOffset.UtcNow
            };
        }
        catch
        {
            return StorageQuotaInfo.Unavailable(quotaGroupHint);
        }
    }

    public async Task<(bool IsReachable, string Message)> TestConnectivityAsync(string remoteSpec, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new[]
        {
            "lsjson", remoteSpec,
            "--max-depth", "1",
            "--config", _paths.RcloneConfigPath,
            "--contimeout", "15s",
            "--retries", "1"
        };

        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (res.IsSuccess)
        {
            return (true, "Cloud account reachable and authenticated.");
        }

        var classified = ErrorClassifier.ClassifyRawMessage(res.StandardError);
        return (false, $"{classified.Title}: {classified.Explanation}");
    }

    public async Task<IReadOnlyList<CloudFileItem>> ListDirectoryAsync(string remoteSpec, bool recursive = false, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new List<string>
        {
            "lsjson",
            remoteSpec,
            "--config", _paths.RcloneConfigPath
        };
        if (recursive)
        {
            args.Add("--recursive");
        }

        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess)
        {
            ThrowClassified(res.StandardError, LocalDriveErrorCode.NetworkDisconnected, $"Failed to browse '{remoteSpec}'.");
        }

        if (string.IsNullOrWhiteSpace(res.StandardOutput))
        {
            return Array.Empty<CloudFileItem>();
        }

        using var doc = JsonDocument.Parse(res.StandardOutput);
        var items = new List<CloudFileItem>();
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            var name = el.TryGetProperty("Name", out var np) ? (np.GetString() ?? string.Empty) : string.Empty;
            var relPath = el.TryGetProperty("Path", out var pp) ? (pp.GetString() ?? name) : name;
            var isDir = el.TryGetProperty("IsDir", out var dp) && dp.GetBoolean();
            var size = TryGetLong(el, "Size") ?? 0L;
            var mime = el.TryGetProperty("MimeType", out var mp) ? (mp.GetString() ?? string.Empty) : string.Empty;
            var id = el.TryGetProperty("ID", out var idp) ? idp.GetString() : null;

            DateTimeOffset modUtc = DateTimeOffset.MinValue;
            if (el.TryGetProperty("ModTime", out var modProp) && DateTimeOffset.TryParse(modProp.GetString(), out var parsedMod))
            {
                modUtc = parsedMod.ToUniversalTime();
            }

            Dictionary<string, string>? hashes = null;
            if (el.TryGetProperty("Hashes", out var hashObj) && hashObj.ValueKind == JsonValueKind.Object)
            {
                hashes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var h in hashObj.EnumerateObject())
                {
                    if (h.Value.GetString() is { } hv)
                    {
                        hashes[h.Name] = hv;
                    }
                }
            }

            items.Add(new CloudFileItem
            {
                Name = name,
                RelativePath = relPath,
                IsDirectory = isDir,
                SizeBytes = isDir ? 0 : Math.Max(0, size),
                ModifiedUtc = modUtc,
                MimeType = mime,
                ItemId = id,
                Hashes = hashes
            });
        }

        return items
            .OrderByDescending(i => i.IsDirectory)
            .ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task CreateDirectoryAsync(string remoteSpec, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new[]
        {
            "mkdir", remoteSpec,
            "--config", _paths.RcloneConfigPath
        };
        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess)
        {
            ThrowClassified(res.StandardError, LocalDriveErrorCode.PermissionDenied, "Failed to create folder.");
        }
    }

    public async Task RenameOrMoveItemAsync(string sourceSpec, string destinationSpec, bool isDirectory, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new[]
        {
            "moveto", sourceSpec, destinationSpec,
            "--config", _paths.RcloneConfigPath
        };
        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess)
        {
            ThrowClassified(res.StandardError, LocalDriveErrorCode.PermissionDenied, "Failed to rename or move item.");
        }
    }

    public async Task DeleteItemAsync(string targetSpec, bool isDirectory, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();
        var args = new[]
        {
            isDirectory ? "purge" : "deletefile",
            targetSpec,
            "--config", _paths.RcloneConfigPath
        };
        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess)
        {
            ThrowClassified(res.StandardError, LocalDriveErrorCode.PermissionDenied, "Failed to delete cloud item.");
        }
    }

    public async Task CopyWithProgressAsync(
        string sourceSpec,
        string destinationSpec,
        bool isSingleFile,
        int concurrency,
        int bandwidthLimitKbps,
        double tpsLimit,
        int maxRetries,
        IProgress<RcloneProgressSnapshot>? progress = null,
        CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();

        var args = new List<string>
        {
            isSingleFile ? "copyto" : "copy",
            sourceSpec,
            destinationSpec,
            "--config", _paths.RcloneConfigPath,
            "--use-json-log",
            "--stats", "400ms",
            "--stats-log-level", "INFO",
            "--transfers", Math.Clamp(concurrency, 1, 32).ToString(),
            "--retries", Math.Clamp(maxRetries, 1, 20).ToString(),
            "--low-level-retries", "10"
        };

        if (tpsLimit > 0)
        {
            args.Add("--tpslimit");
            args.Add(tpsLimit.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture));
        }

        if (bandwidthLimitKbps > 0)
        {
            args.Add("--bwlimit");
            args.Add($"{bandwidthLimitKbps}k");
        }

        var res = await SafeProcessRunner.RunAsync(
            exe,
            args,
            GetEncryptedConfigEnvironment(),
            onStdErrLine: line => TryParseRcloneJsonStats(line, progress),
            ct: ct);

        if (!res.IsSuccess)
        {
            ThrowClassified(res.StandardError, LocalDriveErrorCode.UploadFailed, "File transfer failed.");
        }
    }

    public async Task<bool> VerifyMatchingAsync(string sourceSpec, string destinationSpec, bool isSingleFile, CancellationToken ct = default)
    {
        await EnsureEncryptedConfigInitializedAsync(ct);
        var exe = ResolveExecutablePath();

        if (!isSingleFile)
        {
            // Verify all source files exist at destination with matching size/checksum (--one-way so extra pre-existing dest files do not fail non-destructive backup)
            var args = new[]
            {
                "check", sourceSpec, destinationSpec,
                "--one-way",
                "--size-only",
                "--config", _paths.RcloneConfigPath
            };
            var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
            return res.IsSuccess;
        }

        // Single-file verification: compare file existence & byte size at source vs destination
        var srcSize = await TryGetSingleFileSizeAsync(sourceSpec, ct);
        var dstSize = await TryGetSingleFileSizeAsync(destinationSpec, ct);
        return srcSize.HasValue && dstSize.HasValue && srcSize.Value == dstSize.Value;
    }

    private async Task<long?> TryGetSingleFileSizeAsync(string spec, CancellationToken ct)
    {
        // Local file check first if it's a Windows path like C:\... or \\...
        if ((spec.Length >= 3 && char.IsAsciiLetter(spec[0]) && spec[1] == ':' && (spec[2] == '\\' || spec[2] == '/')) ||
            spec.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return File.Exists(spec) ? new FileInfo(spec).Length : null;
        }

        var exe = ResolveExecutablePath();
        var args = new[]
        {
            "lsjson", spec,
            "--stat",
            "--config", _paths.RcloneConfigPath
        };
        var res = await SafeProcessRunner.RunAsync(exe, args, GetEncryptedConfigEnvironment(), ct: ct);
        if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput))
        {
            return null;
        }

        try
        {
            using var doc = JsonDocument.Parse(res.StandardOutput);
            if (doc.RootElement.TryGetProperty("IsDir", out var isDir) && isDir.GetBoolean())
            {
                return null;
            }
            return TryGetLong(doc.RootElement, "Size");
        }
        catch
        {
            return null;
        }
    }

    private static void TryParseRcloneJsonStats(string line, IProgress<RcloneProgressSnapshot>? progress)
    {
        if (progress is null || string.IsNullOrWhiteSpace(line) || !line.TrimStart().StartsWith('{'))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("stats", out var stats) || stats.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            long bytes = TryGetLong(stats, "bytes") ?? 0L;
            long totalBytes = TryGetLong(stats, "totalBytes") ?? 0L;
            double speed = stats.TryGetProperty("speed", out var sp) && sp.TryGetDouble(out var spd) ? spd : 0.0;
            long? eta = TryGetLong(stats, "eta");

            progress.Report(new RcloneProgressSnapshot(bytes, totalBytes, speed, eta));
        }
        catch
        {
            // Ignore non-JSON or partial log lines
        }
    }

    private string GetOrCreateConfigMasterPassword()
    {
        var existing = _secretStore.GetSecret(ConfigPasswordSecretKey);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            return existing;
        }

        // Pure 64-character uppercase hex key (256 bits of entropy, shell-safe)
        var randomBytes = RandomNumberGenerator.GetBytes(32);
        var generated = Convert.ToHexString(randomBytes);
        _secretStore.SaveSecret(ConfigPasswordSecretKey, generated);
        return generated;
    }

    private static long? TryGetLong(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var prop)) return null;
        if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var val)) return val;
        return null;
    }

    private static void ThrowClassified(string rawError, LocalDriveErrorCode fallbackCode, string fallbackSummary)
    {
        var classified = ErrorClassifier.ClassifyRawMessage(rawError);
        var code = classified.Code == LocalDriveErrorCode.Unknown ? fallbackCode : classified.Code;
        var title = classified.Code == LocalDriveErrorCode.Unknown ? fallbackSummary : classified.Title;
        throw new LocalDriveException(code, title, classified.Explanation, classified.RecoveryAction);
    }

    /// <summary>
    /// Checks (without exposing the token) whether rclone stored a refresh token for the remote, which is what allows
    /// the drive to stay connected after the short-lived access token expires.
    /// Returns null when it cannot be determined.
    /// </summary>
    public async Task<bool?> HasStoredRefreshTokenAsync(string remoteName, CancellationToken ct = default)
    {
        try
        {
            await EnsureEncryptedConfigInitializedAsync(ct);
            var exe = ResolveExecutablePath();
            var res = await SafeProcessRunner.RunAsync(
                exe,
                new[] { "config", "dump", "--config", _paths.RcloneConfigPath },
                GetEncryptedConfigEnvironment(),
                ct: ct);
            if (!res.IsSuccess || string.IsNullOrWhiteSpace(res.StandardOutput)) return null;

            using var doc = JsonDocument.Parse(res.StandardOutput);
            if (!doc.RootElement.TryGetProperty(remoteName.Trim().TrimEnd(':'), out var remote) ||
                !remote.TryGetProperty("token", out var tokenProp) ||
                tokenProp.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            using var tokenDoc = JsonDocument.Parse(tokenProp.GetString() ?? "{}");
            return tokenDoc.RootElement.TryGetProperty("refresh_token", out var rt) &&
                   !string.IsNullOrWhiteSpace(rt.GetString());
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Receives rclone's stderr lines during OAuth, turns the local sign-in link into the real provider URL
    /// (with Google's account picker), reports it to the UI and opens it once in the default browser.
    /// </summary>
    private sealed class OAuthUrlRelay
    {
        private readonly Action<string>? _onUrl;
        private readonly bool _openBrowser;
        private readonly IActivityLogger _logger;
        private readonly CancellationToken _ct;
        private string? _lastLocalUrl;
        private int _browserOpened;

        public OAuthUrlRelay(Action<string>? onUrl, bool openBrowser, IActivityLogger logger, CancellationToken ct)
        {
            _onUrl = onUrl;
            _openBrowser = openBrowser;
            _logger = logger;
            _ct = ct;
        }

        public void OnStdErrLine(string line)
        {
            var localUrl = OAuthHelper.TryExtractSignInUrl(line);
            if (string.IsNullOrWhiteSpace(localUrl) || string.Equals(localUrl, _lastLocalUrl, StringComparison.Ordinal))
            {
                return;
            }
            _lastLocalUrl = localUrl;

            _ = Task.Run(async () =>
            {
                string url = localUrl;
                try
                {
                    url = await OAuthSignInUrlResolver.ResolveProviderUrlAsync(localUrl, _ct);
                }
                catch
                {
                    // Fall back to rclone's local link, which redirects to the same provider page.
                }

                if (_ct.IsCancellationRequested) return;

                var clientId = OAuthHelper.TryExtractClientIdFromAuthUrl(url);
                if (!string.IsNullOrWhiteSpace(clientId))
                {
                    _logger.Info("Accounts", $"Browser sign-in started with OAuth client {OAuthHelper.MaskClientId(clientId)}.");
                }

                _onUrl?.Invoke(url);

                if (_openBrowser && Interlocked.Exchange(ref _browserOpened, 1) == 0)
                {
                    try
                    {
                        OAuthSignInUrlResolver.OpenInDefaultBrowser(url);
                    }
                    catch (Exception ex)
                    {
                        _logger.Warn("Accounts", $"Could not open the default browser automatically ({ex.Message}). Use 'Copy Sign-In Link' instead.");
                    }
                }
            }, _ct);
        }
    }
}
