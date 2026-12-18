using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Providers;
using LocalDrive.Infrastructure.Rclone;

namespace LocalDrive.Infrastructure.Accounts;

public sealed class AccountService : IAccountService
{
    private readonly LocalDriveDatabase _database;
    private readonly IRcloneClient _rcloneClient;
    private readonly ISecretStore _secretStore;
    private readonly IActivityLogger _logger;

    public event EventHandler? AccountsChanged;

    public AccountService(
        LocalDriveDatabase database,
        IRcloneClient rcloneClient,
        ISecretStore secretStore,
        IActivityLogger logger)
    {
        _database = database;
        _rcloneClient = rcloneClient;
        _secretStore = secretStore;
        _logger = logger;
    }

    public IReadOnlyList<CloudProviderDefinition> GetSupportedProviders() =>
        CloudProviderCatalog.GetAll();

    public Task<IReadOnlyList<CloudAccount>> GetAccountsAsync(CancellationToken ct = default) =>
        _database.LoadAccountsAsync(ct);

    public async Task<CloudAccount?> GetAccountByIdAsync(string accountId, CancellationToken ct = default)
    {
        var all = await _database.LoadAccountsAsync(ct);
        return all.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<CloudAccount> ConnectAccountAsync(
        CloudProviderType providerType,
        string displayName,
        string defaultRootFolder,
        bool createDedicatedTestFolder,
        string? customClientId,
        string? customClientSecret,
        IReadOnlyDictionary<string, string>? extraOptions,
        CancellationToken ct = default,
        bool autoOpenBrowser = true,
        string? manualPastedOAuthToken = null,
        Action<string>? onOAuthSignInUrlReady = null,
        bool allowSharedOAuthClient = false)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            throw new ArgumentException("Please enter a display name for this cloud account.", nameof(displayName));
        }

        var trimmedDisplayName = displayName.Trim();
        var existingAccounts = await _database.LoadAccountsAsync(ct);
        if (existingAccounts.Any(a => string.Equals(a.DisplayName.Trim(), trimmedDisplayName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"A cloud account named '{trimmedDisplayName}' is already connected. Choose a distinct account name (for example, '{trimmedDisplayName} (2)').");
        }

        var def = CloudProviderCatalog.GetByType(providerType);
        var accountId = Guid.NewGuid().ToString("N");
        var shortId = accountId[..8];
        var backendType = def.RcloneBackendType;
        bool useBrowserOAuth = def.UsesBrowserOAuth;

        var parameters = new Dictionary<string, string>(def.DefaultRcloneParameters, StringComparer.OrdinalIgnoreCase);

        if (providerType == CloudProviderType.OneDrivePersonal)
        {
            parameters["_preferred_onedrive_kind"] = "personal";
        }
        else if (providerType == CloudProviderType.OneDriveBusiness)
        {
            parameters["_preferred_onedrive_kind"] = "business";
        }

        if (extraOptions is not null)
        {
            foreach (var kv in extraOptions)
            {
                if (string.IsNullOrWhiteSpace(kv.Value)) continue;

                if (providerType == CloudProviderType.CustomRclone)
                {
                    if (string.Equals(kv.Key, "rclone_backend_type", StringComparison.OrdinalIgnoreCase))
                    {
                        backendType = kv.Value.Trim().ToLowerInvariant();
                        continue;
                    }
                    if (string.Equals(kv.Key, "use_oauth_browser", StringComparison.OrdinalIgnoreCase))
                    {
                        useBrowserOAuth = bool.TryParse(kv.Value.Trim(), out var b) && b;
                        continue;
                    }
                    if (string.Equals(kv.Key, "extra_key_values", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (var line in kv.Value.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            var idx = line.IndexOf('=');
                            if (idx > 0)
                            {
                                var k = line[..idx].Trim();
                                var v = line[(idx + 1)..].Trim();
                                if (!string.IsNullOrEmpty(k)) parameters[k] = v;
                            }
                        }
                        continue;
                    }
                }

                parameters[kv.Key.Trim()] = kv.Value.Trim();
            }
        }

        bool hasCustomOAuth = false;
        if (!string.IsNullOrWhiteSpace(customClientId))
        {
            if (providerType == CloudProviderType.GoogleDrive)
            {
                var format = OAuthHelper.ValidateGoogleCredentialFormat(customClientId, customClientSecret);
                if (!format.IsValid)
                {
                    throw new LocalDriveException(
                        LocalDriveErrorCode.InvalidOAuthCredentials,
                        "Google OAuth Credentials Are Invalid",
                        string.Join(" ", format.Problems),
                        "Import the 'Desktop app' credentials JSON from Google Cloud Console, then click Validate Credentials.");
                }
            }

            parameters["client_id"] = customClientId.Trim();
            hasCustomOAuth = true;
            if (!string.IsNullOrWhiteSpace(customClientSecret))
            {
                parameters["client_secret"] = customClientSecret.Trim();
                _secretStore.SaveSecret($"OAuthClientSecret_{accountId}", customClientSecret.Trim());
            }
        }

        bool pastedToken = !string.IsNullOrWhiteSpace(manualPastedOAuthToken);
        if (providerType == CloudProviderType.GoogleDrive && useBrowserOAuth && !hasCustomOAuth && !pastedToken && !allowSharedOAuthClient)
        {
            throw new LocalDriveException(
                LocalDriveErrorCode.InvalidOAuthCredentials,
                "Google OAuth Client Not Configured",
                "Google Drive needs your own Google 'Desktop app' OAuth client. LocalDrive will not silently use another OAuth client.",
                "Import your credentials JSON in Add Account > Google OAuth setup, or explicitly enable rclone's shared client under Advanced Options.");
        }

        // An explicitly pasted token or an explicit opt-in are the only cases where rclone's shared client may be used.
        if (allowSharedOAuthClient || pastedToken)
        {
            parameters[RcloneClient.AllowSharedClientIdParameter] = "true";
        }

        if (!string.IsNullOrWhiteSpace(manualPastedOAuthToken))
        {
            if (!OAuthHelper.TryNormalizePastedOAuthToken(manualPastedOAuthToken, out var normalizedTokenJson, out var tokenError))
            {
                throw new LocalDriveException(
                    LocalDriveErrorCode.AuthenticationFailed,
                    "Invalid Pasted OAuth Token",
                    tokenError ?? "Could not parse the pasted OAuth token.",
                    "Paste valid OAuth token JSON or the full output from `rclone authorize`.");
            }
            parameters["token"] = normalizedTokenJson;
            useBrowserOAuth = false;
        }

        var remoteName = $"ld_{SanitizeRemoteToken(backendType)}_{shortId}";
        _logger.Info("Accounts", $"Starting secure authentication for '{displayName.Trim()}' ({def.DisplayName})...");

        try
        {
            await _rcloneClient.CreateOrUpdateRemoteAsync(
                remoteName,
                backendType,
                parameters,
                triggerInteractiveOAuth: useBrowserOAuth,
                autoOpenBrowser: autoOpenBrowser,
                onOAuthSignInUrlReady: onOAuthSignInUrlReady,
                ct: ct);
        }
        catch
        {
            try
            {
                await _rcloneClient.DeleteRemoteAsync(remoteName, CancellationToken.None);
            }
            catch
            {
                // Ignore best-effort cleanup of incomplete remote stub
            }
            throw;
        }

        var chosenRoot = defaultRootFolder?.Trim().Trim('/', '\\') ?? string.Empty;
        if (createDedicatedTestFolder && string.IsNullOrWhiteSpace(chosenRoot))
        {
            chosenRoot = "LocalDrive-Test";
        }

        if (createDedicatedTestFolder && !string.IsNullOrWhiteSpace(chosenRoot))
        {
            try
            {
                await _rcloneClient.CreateDirectoryAsync($"{remoteName}:{chosenRoot}", ct);
                _logger.Info("Accounts", $"Prepared dedicated test folder '{chosenRoot}' on '{displayName.Trim()}'.");
            }
            catch (Exception ex)
            {
                _logger.Warn("Accounts", $"Could not pre-create test folder '{chosenRoot}' (continuing with root configuration): {ex.Message}");
            }
        }

        var account = new CloudAccount
        {
            Id = accountId,
            DisplayName = displayName.Trim(),
            RcloneRemoteName = remoteName,
            ProviderType = providerType,
            RcloneBackendType = backendType,
            ProviderDisplayName = providerType == CloudProviderType.CustomRclone ? $"Rclone ({backendType})" : def.DisplayName,
            DefaultRootFolder = chosenRoot,
            UsesCustomOAuthClient = hasCustomOAuth,
            UseSandboxTestFolderFirst = createDedicatedTestFolder,
            ConnectionStatus = AccountConnectionStatus.Testing,
            StatusMessage = "Verifying connection and quota..."
        };

        // Verify connectivity & query actual cloud quota
        var (ok, msg) = await _rcloneClient.TestConnectivityAsync(account.BuildRemotePath(), ct);
        account.ConnectionStatus = ok ? AccountConnectionStatus.Connected : AccountConnectionStatus.Error;
        account.StatusMessage = msg;
        account.LastVerifiedUtc = DateTimeOffset.UtcNow;

        if (ok)
        {
            if (useBrowserOAuth)
            {
                var hasRefreshToken = await _rcloneClient.HasStoredRefreshTokenAsync(remoteName, ct);
                if (hasRefreshToken == false)
                {
                    account.StatusMessage = "Connected, but the provider did not return a refresh token. The connection will stop working when the access token expires; use Reauthenticate if that happens.";
                    _logger.Warn("Accounts", $"No refresh token was stored for '{account.DisplayName}'.");
                }
            }

            account.Quota = await _rcloneClient.GetAboutQuotaAsync($"{remoteName}:", string.Empty, ct);
            if (account.Quota.IsAvailable && account.Quota.TotalBytes is > 0 && account.Quota.UsedBytes is >= 0)
            {
                // Fingerprint by backend + total + used/trashed pool or account email when provided
                var identityHint = !string.IsNullOrWhiteSpace(account.AccountEmailOrIdentity)
                    ? $"{backendType}:{account.AccountEmailOrIdentity.Trim().ToLowerInvariant()}"
                    : $"{backendType}:pool:{account.Quota.TotalBytes}:{account.Quota.UsedBytes}";
                account.Quota = account.Quota with { QuotaDeduplicationKey = identityHint };
            }
        }

        await _database.UpsertAccountAsync(account, ct);
        _logger.Success("Accounts", $"Connected cloud account '{account.DisplayName}' ({account.ProviderDisplayName}).", account.StatusMessage);
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        return account;
    }

    public async Task RenameAccountAsync(string accountId, string newDisplayName, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(newDisplayName))
        {
            throw new ArgumentException("Account name cannot be empty.", nameof(newDisplayName));
        }

        var trimmedNewName = newDisplayName.Trim();
        var allAccounts = await _database.LoadAccountsAsync(ct);
        if (allAccounts.Any(a =>
                !string.Equals(a.Id, accountId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(a.DisplayName.Trim(), trimmedNewName, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException(
                $"Another cloud account is already named '{trimmedNewName}'. Choose a unique account name.");
        }

        var account = await GetRequiredAccountAsync(accountId, ct);
        var oldName = account.DisplayName;
        account.DisplayName = trimmedNewName;
        await _database.UpsertAccountAsync(account, ct);
        _logger.Info("Accounts", $"Renamed account '{oldName}' to '{account.DisplayName}'.");
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task UpdateDefaultRootFolderAsync(string accountId, string rootFolder, CancellationToken ct = default)
    {
        var account = await GetRequiredAccountAsync(accountId, ct);
        account.DefaultRootFolder = rootFolder?.Trim().Trim('/', '\\') ?? string.Empty;
        await _database.UpsertAccountAsync(account, ct);
        _logger.Info("Accounts", $"Updated mount root folder for '{account.DisplayName}' to '/{account.DefaultRootFolder}'.");
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    public async Task ReauthenticateAccountAsync(
        string accountId,
        CancellationToken ct = default,
        bool autoOpenBrowser = true,
        Action<string>? onOAuthSignInUrlReady = null)
    {
        var account = await GetRequiredAccountAsync(accountId, ct);
        _logger.Info("Accounts", $"Launching browser OAuth reauthentication for '{account.DisplayName}'...");
        await _rcloneClient.ReauthorizeRemoteInteractiveAsync(
            account.RcloneRemoteName,
            autoOpenBrowser: autoOpenBrowser,
            onOAuthSignInUrlReady: onOAuthSignInUrlReady,
            ct: ct);
        await TestAndRefreshAccountAsync(accountId, ct);
        _logger.Success("Accounts", $"Reauthenticated '{account.DisplayName}' successfully.");
    }

    public async Task<(bool Success, string Message)> TestAndRefreshAccountAsync(string accountId, CancellationToken ct = default)
    {
        var account = await GetRequiredAccountAsync(accountId, ct);
        var (ok, msg) = await _rcloneClient.TestConnectivityAsync(account.BuildRemotePath(), ct);

        if (ok)
        {
            account.ConnectionStatus = AccountConnectionStatus.Connected;
            account.StatusMessage = msg;
            account.LastVerifiedUtc = DateTimeOffset.UtcNow;
            var groupHint = !string.IsNullOrWhiteSpace(account.AccountEmailOrIdentity)
                ? $"{account.RcloneBackendType}:{account.AccountEmailOrIdentity.Trim().ToLowerInvariant()}"
                : string.Empty;
            var quota = await _rcloneClient.GetAboutQuotaAsync($"{account.RcloneRemoteName}:", groupHint, ct);
            if (quota.IsAvailable && string.IsNullOrWhiteSpace(groupHint) && quota.TotalBytes is > 0)
            {
                quota = quota with { QuotaDeduplicationKey = $"{account.RcloneBackendType}:pool:{quota.TotalBytes}:{quota.UsedBytes}" };
            }
            account.Quota = quota;
        }
        else
        {
            var classified = ErrorClassifier.ClassifyRawMessage(msg);
            account.ConnectionStatus = classified.Code switch
            {
                LocalDriveErrorCode.TokenExpired => AccountConnectionStatus.TokenExpired,
                LocalDriveErrorCode.OAuthInvalidGrant => AccountConnectionStatus.TokenExpired,
                LocalDriveErrorCode.AuthenticationFailed => AccountConnectionStatus.AuthenticationRequired,
                LocalDriveErrorCode.OAuthInvalidClient => AccountConnectionStatus.AuthenticationRequired,
                LocalDriveErrorCode.GoogleOAuthAccessDenied => AccountConnectionStatus.AuthenticationRequired,
                LocalDriveErrorCode.CloudApiRateLimited => AccountConnectionStatus.RateLimited,
                LocalDriveErrorCode.NetworkDisconnected => AccountConnectionStatus.NetworkUnreachable,
                _ => AccountConnectionStatus.Error
            };
            account.StatusMessage = msg;
        }

        await _database.UpsertAccountAsync(account, ct);
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        return (ok, msg);
    }

    public async Task RefreshAllQuotasAsync(CancellationToken ct = default)
    {
        var accounts = await _database.LoadAccountsAsync(ct);
        foreach (var account in accounts)
        {
            try
            {
                await TestAndRefreshAccountAsync(account.Id, ct);
            }
            catch (Exception ex)
            {
                _logger.Warn("Accounts", $"Could not refresh quota for '{account.DisplayName}': {ex.Message}");
            }
        }
    }

    public async Task DisconnectAccountAsync(string accountId, CancellationToken ct = default)
    {
        var account = await GetRequiredAccountAsync(accountId, ct);

        // Remove ONLY local Rclone remote configuration and secret metadata — NEVER delete any cloud files
        try
        {
            await _rcloneClient.DeleteRemoteAsync(account.RcloneRemoteName, ct);
        }
        catch (Exception ex)
        {
            _logger.Warn("Accounts", $"Local remote config cleanup warning for '{account.DisplayName}': {ex.Message}");
        }

        _secretStore.DeleteSecret($"OAuthClientSecret_{account.Id}");
        await _database.DeleteAccountAsync(account.Id, ct);

        _logger.Info("Accounts", $"Disconnected '{account.DisplayName}'. Remote cloud files were left untouched.");
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task<CloudAccount> GetRequiredAccountAsync(string accountId, CancellationToken ct) =>
        await GetAccountByIdAsync(accountId, ct)
        ?? throw new KeyNotFoundException($"Cloud account '{accountId}' was not found.");

    private static string SanitizeRemoteToken(string raw)
    {
        var chars = raw.Where(char.IsAsciiLetterOrDigit).ToArray();
        return chars.Length == 0 ? "cloud" : new string(chars).ToLowerInvariant();
    }
}
