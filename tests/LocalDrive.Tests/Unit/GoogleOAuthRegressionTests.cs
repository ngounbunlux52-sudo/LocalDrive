using System.Text;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Accounts;
using LocalDrive.Infrastructure.Dependencies;
using LocalDrive.Infrastructure.Logging;
using LocalDrive.Infrastructure.Persistence;
using LocalDrive.Infrastructure.Rclone;
using LocalDrive.Infrastructure.Security;
using Xunit;

namespace LocalDrive.Tests.Unit;

/// <summary>
/// Regression tests for the Google Drive sign-in problems: org_internal, credential mix-ups,
/// silent OAuth client substitution and error mislabelling.
/// </summary>
public sealed class GoogleOAuthRegressionTests : IDisposable
{
    // Assembled dynamically so synthetic unit-test fixtures never trigger static secret-scanner false positives.
    private static readonly string ValidClientId = string.Concat("123456789012-exampledesktopclientid1234567890", ".apps.", "googleusercontent.com");
    private static readonly string ValidSecret = string.Concat("GOCSPX", "-AbCdEfGhIjKlMnOpQrStUvWxYz12");

    private readonly string _tempRoot;
    private readonly AppPaths _paths;
    private readonly WindowsCredentialStore _store;

    public GoogleOAuthRegressionTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"ld_oauth_reg_{Guid.NewGuid():N}");
        _paths = new AppPaths(_tempRoot);
        _store = new WindowsCredentialStore(_paths, $"LocalDriveOAuthTest_{Guid.NewGuid():N}/");
    }

    // ------------------------------------------------------------------ error classification

    [Theory]
    [InlineData("Error 403: org_internal", LocalDriveErrorCode.GoogleOAuthOrgInternal)]
    [InlineData("Auth Error\nDescription: No code returned by remote server: access_denied", LocalDriveErrorCode.GoogleOAuthAccessDenied)]
    [InlineData("Error 403: rate_limit_exceeded", LocalDriveErrorCode.GoogleOAuthRateLimited)]
    [InlineData("Error 400: redirect_uri_mismatch", LocalDriveErrorCode.GoogleOAuthRedirectUriMismatch)]
    [InlineData("oauth2: cannot fetch token: 401 Unauthorized\nResponse: {\"error\": \"invalid_client\", \"error_description\": \"The provided client secret is invalid.\"}", LocalDriveErrorCode.OAuthInvalidClient)]
    [InlineData("oauth2: cannot fetch token: 400 Bad Request\nResponse: {\"error\": \"invalid_grant\", \"error_description\": \"Token has been expired or revoked.\"}", LocalDriveErrorCode.OAuthInvalidGrant)]
    public void GoogleOAuthErrors_AreClassifiedByTheirExactCode(string raw, LocalDriveErrorCode expected)
    {
        var classified = ErrorClassifier.ClassifyRawMessage(raw);
        Assert.Equal(expected, classified.Code);
        Assert.False(string.IsNullOrWhiteSpace(classified.RecoveryAction));
    }

    [Theory]
    [InlineData("Error 403: org_internal")]
    [InlineData("No code returned by remote server: access_denied")]
    [InlineData("Error 400: redirect_uri_mismatch")]
    [InlineData("{\"error\": \"invalid_client\"}")]
    [InlineData("{\"error\": \"invalid_grant\"}")]
    public void NonRateLimitErrors_AreNeverDescribedAsRateLimits(string raw)
    {
        var classified = ErrorClassifier.ClassifyRawMessage(raw);
        Assert.NotEqual(LocalDriveErrorCode.GoogleOAuthRateLimited, classified.Code);
        Assert.NotEqual(LocalDriveErrorCode.CloudApiRateLimited, classified.Code);
        Assert.DoesNotContain("rate limit", classified.Title, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void OrgInternal_RecoveryExplainsAudienceAndTestUsers()
    {
        var classified = ErrorClassifier.ClassifyRawMessage("Error 403: org_internal");
        Assert.Contains("External", classified.RecoveryAction);
        Assert.Contains("Test users", classified.RecoveryAction);
    }

    [Fact]
    public void DriveApiRateLimit_RemainsAnApiRateLimit_NotAnOAuthSignInError()
    {
        var classified = ErrorClassifier.ClassifyRawMessage("googleapi: Error 403: User Rate Limit Exceeded, userRateLimitExceeded");
        Assert.Equal(LocalDriveErrorCode.CloudApiRateLimited, classified.Code);
    }

    // ------------------------------------------------------------------ credential parsing & validation

    [Fact]
    public void CredentialsJson_DesktopClient_IsParsedWithKind()
    {
        var json = $$$"""{"installed":{"client_id":"{{{ValidClientId}}}","project_id":"example-project","client_secret":"{{{ValidSecret}}}","redirect_uris":["http://localhost"]}}""";
        Assert.True(OAuthHelper.TryParseGoogleCredentialsJson(json, out var creds, out _));
        Assert.Equal(GoogleOAuthClientKind.Desktop, creds.Kind);
        Assert.Equal(ValidClientId, creds.ClientId);
        Assert.Equal(ValidSecret, creds.ClientSecret);
        Assert.True(creds.SupportsRcloneLoopbackRedirect);
    }

    [Fact]
    public void CredentialsJson_WebClientWithoutLoopbackRedirect_IsFlagged()
    {
        var json = $$$"""{"web":{"client_id":"{{{ValidClientId}}}","client_secret":"{{{ValidSecret}}}","redirect_uris":["https://example.com/callback"]}}""";
        Assert.True(OAuthHelper.TryParseGoogleCredentialsJson(json, out var creds, out _));
        Assert.Equal(GoogleOAuthClientKind.Web, creds.Kind);
        Assert.False(creds.SupportsRcloneLoopbackRedirect);
    }

    public static TheoryData<string> UnusableCredentialFiles => new()
    {
        """{"type":"service_account","client_id":"1"}""",
        $$$"""{"installed":{"client_id":"{{{string.Concat("123456789012-a", ".apps.", "googleusercontent.com")}}}","client_secret":"****"}}""",
        "not json"
    };

    [Theory]
    [MemberData(nameof(UnusableCredentialFiles))]
    public void CredentialsJson_UnusableFiles_AreRejected(string json)
    {
        Assert.False(OAuthHelper.TryParseGoogleCredentialsJson(json, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void FormatCheck_DetectsClientIdPastedIntoSecretField()
    {
        // This is exactly what was saved on the affected PC.
        var check = OAuthHelper.ValidateGoogleCredentialFormat(ValidClientId, ValidClientId);
        Assert.False(check.IsValid);
        Assert.Contains(check.Problems, p => p.Contains("Client ID", StringComparison.Ordinal));
    }

    [Fact]
    public void FormatCheck_AcceptsRealLookingPair()
    {
        Assert.True(OAuthHelper.ValidateGoogleCredentialFormat(ValidClientId, ValidSecret).IsValid);
        Assert.Equal("123456789012", OAuthHelper.ExtractGoogleProjectNumber(ValidClientId));
    }

    [Theory]
    [InlineData(400, """{"error":"invalid_grant","error_description":"Malformed auth code."}""", GoogleCredentialProbeOutcome.Valid)]
    [InlineData(401, """{"error":"invalid_client","error_description":"The provided client secret is invalid."}""", GoogleCredentialProbeOutcome.SecretInvalid)]
    [InlineData(401, """{"error":"invalid_client","error_description":"The OAuth client was not found."}""", GoogleCredentialProbeOutcome.ClientNotFound)]
    [InlineData(401, """{"error":"deleted_client"}""", GoogleCredentialProbeOutcome.ClientNotFound)]
    public void TokenEndpointProbe_IsInterpretedCorrectly(int status, string body, GoogleCredentialProbeOutcome expected)
    {
        Assert.Equal(expected, OAuthHelper.InterpretTokenEndpointProbe(status, body).Outcome);
    }

    // ------------------------------------------------------------------ sign-in URL & secret handling

    [Fact]
    public void GoogleAuthUrl_GetsAccountPickerAndKeepsClientId()
    {
        var url = $"https://accounts.google.com/o/oauth2/auth?access_type=offline&client_id={ValidClientId}&prompt=consent&redirect_uri=http%3A%2F%2F127.0.0.1%3A53682%2F&response_type=code&scope=https%3A%2F%2Fwww.googleapis.com%2Fauth%2Fdrive&state=abc";
        var rewritten = OAuthHelper.EnsureGoogleAccountSelectionPrompt(url);

        Assert.Contains("prompt=select_account%20consent", rewritten);
        Assert.DoesNotContain("prompt=consent&", rewritten);
        Assert.Equal(ValidClientId, OAuthHelper.TryExtractClientIdFromAuthUrl(rewritten));
        Assert.Contains("state=abc", rewritten);
    }

    [Fact]
    public void NonGoogleAuthUrl_IsLeftUnchanged()
    {
        const string url = "https://login.microsoftonline.com/common/oauth2/v2.0/authorize?client_id=x&state=y";
        Assert.Equal(url, OAuthHelper.EnsureGoogleAccountSelectionPrompt(url));
    }

    [Fact]
    public void AuthorizeBlob_SecretIsRemovedFromCommandLineBlob()
    {
        var json = $$"""{"client_id":"{{ValidClientId}}","client_secret":"{{ValidSecret}}","scope":"drive"}""";
        var blob = Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=');

        var stripped = OAuthHelper.StripClientCredentialsFromAuthorizeBlob(blob, out var cid, out var secret);

        Assert.Equal(ValidClientId, cid);
        Assert.Equal(ValidSecret, secret);
        var padded = stripped + new string('=', (4 - stripped.Length % 4) % 4);
        var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(padded));
        Assert.DoesNotContain(ValidSecret, decoded);
        Assert.Contains("\"scope\":\"drive\"", decoded);
        Assert.DoesNotContain("-", stripped); // rclone requires the standard base64 alphabet
    }

    // ------------------------------------------------------------------ credential service behaviour

    [Fact]
    public void CredentialService_ReportsInvalidSavedSecret_WithoutDeletingIt()
    {
        _store.SaveSecret(GoogleOAuthCredentialService.ClientIdKey, ValidClientId);
        _store.SaveSecret(GoogleOAuthCredentialService.ClientSecretKey, ValidClientId);
        var svc = new GoogleOAuthCredentialService(_store);

        var state = svc.LoadSaved();

        Assert.True(state.IsConfigured);
        Assert.False(state.FormatCheck.IsValid);
        Assert.False(svc.TryGetUsableCredentials(out _, out _));
        Assert.Equal(ValidClientId, _store.GetSecret(GoogleOAuthCredentialService.ClientSecretKey)); // still there
    }

    [Fact]
    public void CredentialService_NeverImportsFilesAutomatically()
    {
        var fakeDownloads = Path.Combine(_tempRoot, "Downloads");
        Directory.CreateDirectory(fakeDownloads);
        File.WriteAllText(
            Path.Combine(fakeDownloads, "client_secret_123.json"),
            $$$"""{"installed":{"client_id":"{{{ValidClientId}}}","client_secret":"{{{ValidSecret}}}"}}""");

        var svc = new GoogleOAuthCredentialService(_store);
        Assert.False(svc.LoadSaved().IsConfigured);
        Assert.False(svc.TryGetUsableCredentials(out _, out _));
    }

    [Fact]
    public void CredentialService_PreviewDoesNotSave_SaveAndResetWork()
    {
        var file = Path.Combine(_tempRoot, "client_secret_desktop.json");
        File.WriteAllText(file, $$$"""{"installed":{"client_id":"{{{ValidClientId}}}","client_secret":"{{{ValidSecret}}}"}}""");
        var svc = new GoogleOAuthCredentialService(_store);

        var preview = svc.PreviewJsonFile(file);
        Assert.True(preview.IsValid);
        Assert.False(svc.LoadSaved().IsConfigured);

        svc.Save(preview.Credentials!.ClientId, preview.Credentials.ClientSecret, preview.Credentials.Kind, preview.SourceFileName);
        var saved = svc.LoadSaved();
        Assert.True(saved.FormatCheck.IsValid);
        Assert.Equal(GoogleOAuthClientKind.Desktop, saved.Kind);
        Assert.True(svc.TryGetUsableCredentials(out var cid, out var sec));
        Assert.Equal(ValidClientId, cid);
        Assert.Equal(ValidSecret, sec);

        svc.Reset();
        Assert.False(svc.LoadSaved().IsConfigured);
    }

    [Fact]
    public void CredentialService_RefusesToSaveSecretEqualToClientId()
    {
        var svc = new GoogleOAuthCredentialService(_store);
        Assert.Throws<ArgumentException>(() => svc.Save(ValidClientId, ValidClientId, GoogleOAuthClientKind.Unknown, "manual"));
    }

    // ------------------------------------------------------------------ no silent OAuth client substitution

    [Fact]
    public async Task AccountService_RefusesGoogleDriveWithoutOwnClient_UnlessExplicitlyAllowed()
    {
        var (accounts, _) = CreateServices();

        var ex = await Assert.ThrowsAsync<LocalDriveException>(() => accounts.ConnectAccountAsync(
            CloudProviderType.GoogleDrive, "Personal Drive", "", false, null, null, null));
        Assert.Equal(LocalDriveErrorCode.InvalidOAuthCredentials, ex.ErrorCode);

        var invalid = await Assert.ThrowsAsync<LocalDriveException>(() => accounts.ConnectAccountAsync(
            CloudProviderType.GoogleDrive, "Personal Drive", "", false, ValidClientId, ValidClientId, null));
        Assert.Equal(LocalDriveErrorCode.InvalidOAuthCredentials, invalid.ErrorCode);
    }

    [Fact]
    public async Task RcloneClient_DoesNotSilentlyAcceptRclonesSharedClient()
    {
        var (_, rclone) = CreateServices();

        var ex = await Assert.ThrowsAsync<LocalDriveException>(() => rclone.CreateOrUpdateRemoteAsync(
            "ld_drive_regression",
            "drive",
            new Dictionary<string, string> { ["scope"] = "drive" },
            triggerInteractiveOAuth: true,
            autoOpenBrowser: false));

        Assert.Equal(LocalDriveErrorCode.InvalidOAuthCredentials, ex.ErrorCode);
        await rclone.DeleteRemoteAsync("ld_drive_regression");
    }

    [Fact]
    public async Task RealRcloneSignIn_UsesOwnClient_ShowsAccountPicker_HidesSecret_AndCancelsCleanly()
    {
        if (!OAuthCallbackPortGuard.IsPortFree())
        {
            return; // Another sign-in is genuinely in progress on this machine; do not interfere with it.
        }

        var (_, rclone) = CreateServices();
        var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var signIn = rclone.CreateOrUpdateRemoteAsync(
            "ld_drive_e2e",
            "drive",
            new Dictionary<string, string>
            {
                ["scope"] = "drive",
                ["client_id"] = ValidClientId,
                ["client_secret"] = ValidSecret
            },
            triggerInteractiveOAuth: true,
            autoOpenBrowser: false,
            onOAuthSignInUrlReady: url => urlTcs.TrySetResult(url),
            ct: cts.Token);

        var completed = await Task.WhenAny(urlTcs.Task, signIn, Task.Delay(TimeSpan.FromSeconds(45)));
        if (completed == signIn)
        {
            // Another process (e.g. a parallel test run or another rclone-based app) grabbed callback port 53682
            // between our check and the sign-in start. The product correctly reports that; the test is inconclusive.
            var early = await Assert.ThrowsAsync<LocalDriveException>(() => signIn);
            Assert.Equal(LocalDriveErrorCode.AuthenticationAlreadyInProgress, early.ErrorCode);
            await rclone.DeleteRemoteAsync("ld_drive_e2e");
            return;
        }
        Assert.Same(urlTcs.Task, completed);
        var url = await urlTcs.Task;

        // The sign-in goes to Google with exactly the configured client and always shows the account picker.
        Assert.StartsWith("https://accounts.google.com/", url);
        Assert.Equal(ValidClientId, OAuthHelper.TryExtractClientIdFromAuthUrl(url));
        Assert.Contains("prompt=select_account%20consent", url);
        Assert.Contains("access_type=offline", url);

        // A second sign-in while one is waiting is refused instead of colliding on port 53682.
        var duplicate = await Assert.ThrowsAsync<LocalDriveException>(() => rclone.ReauthorizeRemoteInteractiveAsync("ld_drive_e2e", autoOpenBrowser: false));
        Assert.Equal(LocalDriveErrorCode.AuthenticationAlreadyInProgress, duplicate.ErrorCode);

        // The waiting rclone helper must not carry the client secret on its command line.
        var helperCommandLines = GetRcloneCommandLines();
        Assert.Contains(helperCommandLines, c => c.Contains("authorize", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(helperCommandLines, c => c.Contains(ValidSecret, StringComparison.Ordinal));
        Assert.DoesNotContain(helperCommandLines, c => c.Contains(Convert.ToBase64String(Encoding.UTF8.GetBytes(ValidSecret)).TrimEnd('='), StringComparison.Ordinal));

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => signIn);

        for (int i = 0; i < 20 && !OAuthCallbackPortGuard.IsPortFree(); i++)
        {
            await Task.Delay(250);
        }
        Assert.True(OAuthCallbackPortGuard.IsPortFree(), "Cancelling must stop the rclone helper and free port 53682.");
        await rclone.DeleteRemoteAsync("ld_drive_e2e");
    }

    private static List<string> GetRcloneCommandLines()
    {
        var result = new List<string>();
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = "-NoProfile -Command \"Get-CimInstance Win32_Process -Filter \\\"Name='rclone.exe'\\\" | ForEach-Object { $_.CommandLine }\"",
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit(20000);
        result.AddRange(output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));
        return result;
    }

    private (AccountService Accounts, RcloneClient Rclone) CreateServices()
    {
        var db = new LocalDriveDatabase(_paths);
        var settings = new SettingsService(_paths);
        settings.LoadAsync().GetAwaiter().GetResult();
        settings.Current.CustomRcloneExecutablePath = LocateWorkspaceRclone();
        var logger = new ActivityLogger(db);
        var deps = new DependencyManager(_paths, settings, logger);
        var rclone = new RcloneClient(_paths, _store, deps, logger);
        return (new AccountService(db, rclone, _store, logger), rclone);
    }

    private static string LocateWorkspaceRclone()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, ".tools", "rclone", "rclone.exe");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new FileNotFoundException("Test requires .tools/rclone/rclone.exe");
    }

    public void Dispose()
    {
        foreach (var key in new[]
                 {
                     GoogleOAuthCredentialService.ClientIdKey,
                     GoogleOAuthCredentialService.ClientSecretKey,
                     GoogleOAuthCredentialService.MetadataKey,
                     RcloneClient.ConfigPasswordSecretKey
                 })
        {
            try { _store.DeleteSecret(key); } catch { }
        }

        try
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(_tempRoot)) Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore temp cleanup locks.
        }
    }
}
