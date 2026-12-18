using LocalDrive.Core.Errors;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Rclone;
using LocalDrive.Infrastructure.Security;
using Xunit;

namespace LocalDrive.Tests.Unit;

public sealed class ValidationAndEngineUnitTests
{
    [Theory]
    [InlineData("A", false)]
    [InlineData("B:", false)]
    [InlineData("C:", false)]
    [InlineData("", false)]
    [InlineData("1:", false)]
    [InlineData("GG", false)]
    [InlineData("G:", true)]
    [InlineData("m", true)]
    public void DriveLetterValidator_EnforcesReservedAndValidLetters(string candidate, bool expectedValid)
    {
        var activeDrives = new[] { 'C', 'D' };
        var configured = new[] { 'H' };

        var res = DriveLetterValidator.Validate(candidate, activeDrives, configured);
        Assert.Equal(expectedValid, res.IsValid);
    }

    [Fact]
    public void DriveLetterValidator_DetectsPhysicalAndConfiguredConflicts()
    {
        var physicalConflict = DriveLetterValidator.Validate("F:", existingSystemDrives: new[] { 'C', 'F' });
        Assert.False(physicalConflict.IsValid);
        Assert.Contains("already in use", physicalConflict.ErrorReason, StringComparison.OrdinalIgnoreCase);

        var accountConflict = DriveLetterValidator.Validate("G:", existingSystemDrives: new[] { 'C' }, configuredMountLetters: new[] { 'G' });
        Assert.False(accountConflict.IsValid);
        Assert.Contains("already assigned", accountConflict.ErrorReason, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Project Report 2026.pdf", true)]
    [InlineData("CON", false)]
    [InlineData("aux.txt", false)]
    [InlineData("LPT1.doc", false)]
    [InlineData("bad:name.txt", false)]
    [InlineData("bad*name?.txt", false)]
    [InlineData("trailing_dot.", false)]
    [InlineData("trailing_space ", false)]
    public void WindowsFilenameValidator_RejectsUnsupportedNamesAndSuggestsSafeAlternative(string filename, bool expectedValid)
    {
        var res = WindowsFilenameValidator.Validate(filename);
        Assert.Equal(expectedValid, res.IsValid);
        if (!expectedValid)
        {
            var sanitizedCheck = WindowsFilenameValidator.Validate(res.SanitizedSuggestion);
            Assert.True(sanitizedCheck.IsValid);
        }
    }

    [Fact]
    public void CachePathValidator_BlocksVirtualCloudDriveAndUncPaths()
    {
        var virtualLetters = new[] { 'G', 'H' };

        var insideVirtual = CachePathValidator.Validate(@"G:\LocalDriveCache", virtualLetters);
        Assert.False(insideVirtual.IsValid);
        Assert.Contains("virtual cloud drive", insideVirtual.ErrorMessage, StringComparison.OrdinalIgnoreCase);

        var unc = CachePathValidator.Validate(@"\\server\share\cache", virtualLetters);
        Assert.False(unc.IsValid);

        var validTemp = CachePathValidator.Validate(Path.Combine(Path.GetTempPath(), "ld_valid_cache"), virtualLetters);
        Assert.True(validTemp.IsValid);
    }

    [Fact]
    public void RcloneMountArgumentBuilder_GeneratesSafeDiscreteArguments()
    {
        var account = new CloudAccount
        {
            DisplayName = "Personal Google Drive",
            RcloneRemoteName = "ld_drive_1234",
            DefaultRootFolder = "Work/2026"
        };
        var cfg = new MountConfiguration
        {
            AccountId = account.Id,
            DriveLetter = 'g',
            VolumeName = "Google Drive (Personal)",
            CacheSizeTargetBytes = 5L * 1024 * 1024 * 1024,
            MinFreeDiskSpaceBytes = 10L * 1024 * 1024 * 1024,
            IsReadOnly = true,
            PresentAsNetworkDrive = true,
            BandwidthLimitKbps = 4096
        };

        var args = RcloneMountArgumentBuilder.BuildMountArguments(
            account,
            cfg,
            @"C:\Users\Test\rclone.conf",
            @"F:\Cache\vfs",
            55123,
            "ld_rc_user",
            "secret_rc_pass");

        Assert.Equal("mount", args[0]);
        Assert.Equal("ld_drive_1234:Work/2026", args[1]);
        Assert.Equal("G:", args[2]);
        Assert.Contains("--vfs-cache-mode", args);
        Assert.Contains("full", args);
        Assert.Contains("5G", args);
        Assert.Contains("10G", args);
        Assert.Contains("--read-only", args);
        Assert.Contains("--network-mode", args);
        Assert.Contains("127.0.0.1:55123", args);
        Assert.Contains("4096k", args);
    }

    [Fact]
    public void AggregatedQuotaSummary_DeduplicatesSharedAccountQuotasAndHandlesUnavailable()
    {
        var gdriveRoot = new CloudAccount
        {
            DisplayName = "Google Drive Full",
            RcloneBackendType = "drive",
            Quota = new StorageQuotaInfo
            {
                IsAvailable = true,
                TotalBytes = 100L * 1024 * 1024 * 1024,
                UsedBytes = 40L * 1024 * 1024 * 1024,
                FreeBytes = 60L * 1024 * 1024 * 1024,
                QuotaDeduplicationKey = "drive:alice@gmail.com"
            }
        };

        var gdriveSubfolderSamePool = new CloudAccount
        {
            DisplayName = "Google Drive Work Folder",
            RcloneBackendType = "drive",
            Quota = new StorageQuotaInfo
            {
                IsAvailable = true,
                TotalBytes = 100L * 1024 * 1024 * 1024,
                UsedBytes = 40L * 1024 * 1024 * 1024,
                FreeBytes = 60L * 1024 * 1024 * 1024,
                QuotaDeduplicationKey = "drive:alice@gmail.com"
            }
        };

        var oneDriveDistinct = new CloudAccount
        {
            DisplayName = "OneDrive Personal",
            RcloneBackendType = "onedrive",
            Quota = new StorageQuotaInfo
            {
                IsAvailable = true,
                TotalBytes = 1000L * 1024 * 1024 * 1024,
                UsedBytes = 200L * 1024 * 1024 * 1024,
                FreeBytes = 800L * 1024 * 1024 * 1024,
                QuotaDeduplicationKey = "onedrive:alice@outlook.com"
            }
        };

        var s3NoQuota = new CloudAccount
        {
            DisplayName = "S3 Archive",
            RcloneBackendType = "s3",
            Quota = StorageQuotaInfo.Unavailable()
        };

        var summary = AggregatedQuotaSummary.Aggregate(new[] { gdriveRoot, gdriveSubfolderSamePool, oneDriveDistinct, s3NoQuota });

        Assert.Equal(4, summary.TotalAccounts);
        Assert.Equal(1, summary.DeduplicatedSharedAccounts);
        Assert.Equal(1100L * 1024 * 1024 * 1024, summary.TotalBytes);
        Assert.Equal(240L * 1024 * 1024 * 1024, summary.UsedBytes);
        Assert.Equal(860L * 1024 * 1024 * 1024, summary.RemainingBytes);
    }

    [Fact]
    public void SensitiveLogRedactor_ScrubsTokensPasswordsAndAuthHeaders()
    {
        var dirtyLog = """
            POST /vfs/stats Authorization: Basic dXNlcjpzZWNyZXQ=
            token = {"access_token":"ya29.a0AfH6SMBx_SECRET","refresh_token":"1//0g_REFRESH_SECRET"}
            --rc-pass SuperSecretRc999 client_secret = my_oauth_secret RCLONE_CONFIG_PASS=ABCDEF123456
            """;

        var redacted = SensitiveLogRedactor.Redact(dirtyLog);

        Assert.DoesNotContain("ya29.a0AfH6SMBx_SECRET", redacted);
        Assert.DoesNotContain("1//0g_REFRESH_SECRET", redacted);
        Assert.DoesNotContain("dXNlcjpzZWNyZXQ=", redacted);
        Assert.DoesNotContain("SuperSecretRc999", redacted);
        Assert.DoesNotContain("my_oauth_secret", redacted);
        Assert.DoesNotContain("ABCDEF123456", redacted);
        Assert.Contains("[REDACTED]", redacted);
    }

    [Theory]
    [InlineData("oauth2: token expired and refresh token is not set", LocalDriveErrorCode.TokenExpired)]
    [InlineData("googleapi: Error 403: The user's Drive storage quota has been exceeded., storageQuotaExceeded", LocalDriveErrorCode.CloudQuotaExceeded)]
    [InlineData("HTTP error 429 (429 Too Many Requests) rateLimitExceeded", LocalDriveErrorCode.CloudApiRateLimited)]
    [InlineData("There is not enough space on the disk.", LocalDriveErrorCode.InsufficientLocalDiskSpace)]
    [InlineData("Cannot create WinFsp-FUSE file system: mount point in use.", LocalDriveErrorCode.DriveLetterInUse)]
    [InlineData("dial tcp: lookup www.googleapis.com: no such host", LocalDriveErrorCode.NetworkDisconnected)]
    [InlineData("listen tcp 127.0.0.1:53682: bind: Only one usage of each socket address", LocalDriveErrorCode.AuthenticationAlreadyInProgress)]
    public void ErrorClassifier_MapsRealProviderAndSystemErrorsToActionableCodes(string rawMessage, LocalDriveErrorCode expectedCode)
    {
        var classified = ErrorClassifier.ClassifyRawMessage(rawMessage);
        Assert.Equal(expectedCode, classified.Code);
        Assert.False(string.IsNullOrWhiteSpace(classified.RecoveryAction));
    }

    [Fact]
    public void OAuthHelper_ExtractsLiveSignInUrlAndIgnoresRedirectNotice()
    {
        var redirectNotice = "2026/12/16 23:44:31 NOTICE: Make sure your Redirect URL is set to \"http://127.0.0.1:53682/\" in your custom config.";
        Assert.Null(OAuthHelper.TryExtractSignInUrl(redirectNotice));

        var liveLinkLine = "2026/12/16 23:44:32 NOTICE: If your browser doesn't open automatically go to the following link: http://127.0.0.1:53682/auth?state=AbCdEf_12345";
        var url = OAuthHelper.TryExtractSignInUrl(liveLinkLine);
        Assert.Equal("http://127.0.0.1:53682/auth?state=AbCdEf_12345", url);
    }

    [Fact]
    public void OAuthHelper_ParsesRcloneAuthorizeCommandAndNormalizesPastedTokens()
    {
        var help = "Execute the following on the machine:\n\trclone authorize \"drive\" \"eyJzY29wZSI6ImRyaXZlIn0\"\nThen paste.";
        Assert.True(OAuthHelper.TryExtractRcloneAuthorizeCommandArgs(help, out var backend, out var blob));
        Assert.Equal("drive", backend);
        Assert.Equal("eyJzY29wZSI6ImRyaXZlIn0", blob);

        // 1. Direct JSON token paste
        var rawJson = """{"access_token":"ya29.direct","token_type":"Bearer","refresh_token":"1//ref","expiry":"2030-01-01T00:00:00Z"}""";
        Assert.True(OAuthHelper.TryNormalizePastedOAuthToken(rawJson, out var norm1, out _));
        Assert.Contains("ya29.direct", norm1);

        // 2. Wrapped `rclone authorize` base64 output paste (`---> ... <---End paste`)
        var wrappedInner = """{"token":"{\"access_token\":\"ya29.b64\",\"refresh_token\":\"1//b64ref\"}"}""";
        var b64 = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(wrappedInner)).TrimEnd('=');
        var authorizeConsolePaste = $"Paste the following into your remote machine --->\n{b64}\n<---End paste";

        Assert.True(OAuthHelper.TryNormalizePastedOAuthToken(authorizeConsolePaste, out var norm2, out _));
        Assert.Contains("ya29.b64", norm2);
        Assert.Contains("1//b64ref", norm2);
    }

    [Fact]
    public void OAuthHelper_ParsesGoogleDownloadedClientSecretJsonFile()
    {
        var expectedId = string.Concat("123456789012-example", ".apps.", "googleusercontent.com");
        var expectedSecret = string.Concat("GOCSPX", "-ValidTestSecret123");
        var googleJson = $$$"""
            {
              "installed": {
                "client_id": "{{{expectedId}}}",
                "project_id": "example-project-1234",
                "auth_uri": "https://accounts.google.com/o/oauth2/auth",
                "token_uri": "https://oauth2.googleapis.com/token",
                "client_secret": "{{{expectedSecret}}}"
              }
            }
            """;

        Assert.True(OAuthHelper.TryParseGoogleClientSecretJson(googleJson, out var cid, out var csec, out _));
        Assert.Equal(expectedId, cid);
        Assert.Equal(expectedSecret, csec);
    }
}
