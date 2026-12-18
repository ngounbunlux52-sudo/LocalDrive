namespace LocalDrive.Core.Errors;

public sealed record ClassifiedError(
    LocalDriveErrorCode Code,
    string Title,
    string Explanation,
    string RecoveryAction,
    bool IsRetryable);

public static class ErrorClassifier
{
    public static ClassifiedError Classify(Exception exception)
    {
        if (exception is LocalDriveException lde)
        {
            return new ClassifiedError(
                lde.ErrorCode,
                lde.UserFriendlyTitle,
                lde.Message,
                lde.RecoverySuggestion,
                IsRetryableCode(lde.ErrorCode));
        }

        return ClassifyRawMessage(exception.Message);
    }

    public static ClassifiedError ClassifyRawMessage(string? rawError)
    {
        var text = rawError ?? string.Empty;
        var lower = text.ToLowerInvariant();

        if (lower.Contains("rclone.exe") && (lower.Contains("not found") || lower.Contains("missing") || lower.Contains("cannot find")))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.RcloneMissing,
                "Rclone Cloud Engine Missing",
                "The Rclone executable could not be found at the configured path.",
                "Open Dependency Setup in Settings or click 'Repair Dependencies' to download and verify the official Rclone release.",
                IsRetryable: true);
        }

        if ((lower.Contains("already exists") && lower.Contains("mount")) ||
            (lower.Contains("drive letter") && lower.Contains("in use")) ||
            lower.Contains("mount point in use"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.DriveLetterInUse,
                "Drive Letter Already In Use",
                "The selected Windows drive letter is currently occupied by a physical drive, network share, or another virtual mount.",
                "Choose a different available drive letter in My Cloud Drives.",
                IsRetryable: false);
        }

        if (lower.Contains("cannot find winfsp") ||
            lower.Contains("winfsp is not installed") ||
            lower.Contains("failed to load winfsp") ||
            (lower.Contains("winfsp") && (lower.Contains("missing") || lower.Contains("not found"))))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.WinFspMissing,
                "WinFsp Virtual Filesystem Driver Missing",
                "Windows File System Proxy (WinFsp) is not installed or its driver service is not running.",
                "Run the Dependency Setup Wizard to install the official signed WinFsp MSI package (requires Administrator approval).",
                IsRetryable: true);
        }

        var oauthError = TryClassifyOAuthError(lower);
        if (oauthError is not null)
        {
            return oauthError;
        }

        if (lower.Contains("token expired") || lower.Contains("oauth2: token expired") || lower.Contains("refresh token") || lower.Contains("401 unauthorized"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.TokenExpired,
                "Cloud Account Session Expired",
                "Your cloud provider OAuth access or refresh token has expired or was revoked.",
                "Go to My Cloud Drives and click 'Reauthenticate' on this account to sign in securely via your browser.",
                IsRetryable: false);
        }

        if (lower.Contains("oauth") || lower.Contains("authentication failed"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.AuthenticationFailed,
                "Cloud Sign-In Failed",
                "The cloud provider rejected the OAuth 2.0 sign-in request.",
                "Retry the browser sign-in. Check Activity and Logs for the exact provider response.",
                IsRetryable: true);
        }

        if (lower.Contains("storagequotaexceeded") || lower.Contains("quota exceeded") || lower.Contains("insufficientstorage") || lower.Contains("507 insufficient storage"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.CloudQuotaExceeded,
                "Cloud Storage Quota Full",
                "Your remote cloud account has reached its maximum storage allowance and cannot accept new uploads.",
                "Free up space in your cloud account (including emptying the remote cloud trash) or upgrade your cloud storage plan, then retry pending uploads.",
                IsRetryable: false);
        }

        if (lower.Contains("there is not enough space on the disk") || lower.Contains("enospc") || lower.Contains("no space left on device") || lower.Contains("insufficient local disk"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.InsufficientLocalDiskSpace,
                "Low Physical Disk Space",
                "Your local physical drive does not have enough free disk space for the VFS streaming cache.",
                "Open Cache Management to run 'Safe Cache Cleanup' or move the VFS cache folder to another physical disk with more available space.",
                IsRetryable: true);
        }

        if (lower.Contains("rate_limit") || lower.Contains("ratelimitexceeded") || lower.Contains("userRateLimitExceeded".ToLowerInvariant()) || lower.Contains("429 too many requests") || lower.Contains("throttl") || lower.Contains("retry-after"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.CloudApiRateLimited,
                "Cloud Provider Rate Limit Reached",
                "The cloud API temporarily throttled requests due to high request concurrency.",
                "LocalDrive automatically backs off and retries. If this happens frequently, reduce Concurrency or the API TPS limit in Settings.",
                IsRetryable: true);
        }

        if (lower.Contains("no such host") || lower.Contains("dial tcp") || lower.Contains("connection reset") || lower.Contains("network is unreachable") || lower.Contains("wsarecv") || lower.Contains("tls handshake timeout") || lower.Contains("i/o timeout"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.NetworkDisconnected,
                "Network Connection Interrupted",
                "LocalDrive could not reach the cloud provider due to a network interruption or DNS failure.",
                "Check your internet connection or VPN. Active transfers and auto-reconnect drives will resume automatically once connectivity returns.",
                IsRetryable: true);
        }

        if (lower.Contains("403 forbidden") || lower.Contains("permission denied") || lower.Contains("access is denied") || lower.Contains("insufficientpermissions"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.PermissionDenied,
                "Permission Denied",
                "Either the drive is mounted in Read-Only mode or your cloud account lacks write permission on this folder.",
                "Check whether the drive is set to Read-Only mode in My Cloud Drives, or verify folder sharing permissions in your cloud account.",
                IsRetryable: false);
        }

        if (lower.Contains("device or resource busy") || lower.Contains("files are open") || lower.Contains("in use by another process") || lower.Contains("lock"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.UnmountBlockedByOpenFiles,
                "Files Are Currently Open on Virtual Drive",
                "One or more files on the virtual drive are currently open in a Windows application or File Explorer.",
                "Save and close any open documents or File Explorer windows pointing to this drive, then unmount again.",
                IsRetryable: true);
        }

        if (lower.Contains("invalid character") || lower.Contains("reserved device name") || lower.Contains("filename"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.UnsupportedWindowsFilename,
                "Unsupported Windows Filename",
                "The file or folder name contains characters or reserved Windows device names (CON, PRN, AUX, NUL, < > : \" / \\ | ? *) not allowed by Windows.",
                "Rename the file using standard characters without trailing spaces or periods.",
                IsRetryable: false);
        }

        return new ClassifiedError(
            LocalDriveErrorCode.Unknown,
            "Operation Encountered an Error",
            string.IsNullOrWhiteSpace(text) ? "An unexpected error occurred while performing the cloud storage operation." : text.Trim(),
            "Review Activity & Logs for detailed diagnostics, check your internet connection, and retry the operation.",
            IsRetryable: true);
    }

    /// <summary>
    /// Classifies OAuth 2.0 errors by their exact protocol error code. Each Google error has a different cause
    /// and fix, so they must never be collapsed into a generic "rate limit" or "sign-in failed" message.
    /// Note: org_internal, rate_limit_exceeded and redirect_uri_mismatch are normally displayed by Google only in
    /// the browser and are not returned to LocalDrive; they are classified here only when the text is actually received.
    /// </summary>
    private static ClassifiedError? TryClassifyOAuthError(string lower)
    {
        if (lower.Contains("org_internal"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.GoogleOAuthOrgInternal,
                "Google OAuth App Is Internal-Only (403 org_internal)",
                "The Google Cloud OAuth app's Audience is set to 'Internal', so Google only allows accounts that belong to the app owner's Google Workspace organization. Personal Gmail accounts are blocked by Google.",
                "In Google Cloud Console open Google Auth Platform > Audience and change User type from Internal to External ('Make external', Publishing status 'Testing'), then add each Gmail address under Test users. If 'Make external' is unavailable, ask your Workspace administrator or create the OAuth client in a project with no organization.",
                IsRetryable: false);
        }

        if (lower.Contains("redirect_uri_mismatch"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.GoogleOAuthRedirectUriMismatch,
                "OAuth Redirect URI Mismatch (400 redirect_uri_mismatch)",
                "The OAuth client does not allow the loopback callback address http://127.0.0.1:53682/ used by LocalDrive.",
                "Create an OAuth client of type 'Desktop app' (loopback addresses are allowed automatically), or add http://127.0.0.1:53682/ to the Authorized redirect URIs of a Web client.",
                IsRetryable: false);
        }

        if (lower.Contains("rate_limit_exceeded"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.GoogleOAuthRateLimited,
                "OAuth App Sign-In Rate Limit (403 rate_limit_exceeded)",
                "Google temporarily limited how many new users can authorize this OAuth app.",
                "Wait and retry later. If you are using rclone's shared OAuth client, use your own Desktop OAuth client instead.",
                IsRetryable: true);
        }

        if (lower.Contains("invalid_client") || lower.Contains("deleted_client") || lower.Contains("unauthorized_client") || lower.Contains("disabled_client"))
        {
            var detail = lower.Contains("client secret is invalid")
                ? "Google rejected the OAuth Client Secret for this Client ID."
                : lower.Contains("not found") || lower.Contains("deleted_client")
                    ? "Google could not find this OAuth Client ID (it may be mistyped or deleted)."
                    : "Google rejected the OAuth client credentials.";
            return new ClassifiedError(
                LocalDriveErrorCode.OAuthInvalidClient,
                "Invalid OAuth Client (401 invalid_client)",
                detail,
                "Re-import the Desktop app credentials JSON downloaded from Google Cloud Console (Add Account > Import Credentials JSON), then click Validate Credentials.",
                IsRetryable: false);
        }

        if (lower.Contains("invalid_grant"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.OAuthInvalidGrant,
                "OAuth Grant Expired or Revoked (invalid_grant)",
                "Google rejected the authorization code or refresh token. It may have expired, been revoked, been issued to a different OAuth client, or the app is in 'Testing' mode where refresh tokens expire after 7 days.",
                "Reauthenticate the account. If it keeps expiring, publish the OAuth app to 'In production' in Google Auth Platform > Audience.",
                IsRetryable: false);
        }

        if (lower.Contains("access_denied"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.GoogleOAuthAccessDenied,
                "Access Not Granted (access_denied)",
                "The provider returned access_denied: the sign-in was cancelled in the browser or the requested access was not granted.",
                "Retry and click Continue/Allow on the consent screen. For Google apps in 'Testing' mode, make sure the Gmail address is listed under Google Auth Platform > Audience > Test users.",
                IsRetryable: true);
        }

        if (lower.Contains("127.0.0.1:53682") && lower.Contains("bind"))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.AuthenticationAlreadyInProgress,
                "Another Sign-In Is Using Port 53682",
                "Another OAuth sign-in listener is already waiting on localhost port 53682.",
                "Cancel the other sign-in (in LocalDrive or another rclone-based app) and try again.",
                IsRetryable: true);
        }

        if (lower.Contains("authentication timed out") ||
            lower.Contains("sign-in timed out") ||
            lower.Contains("oauth timeout") ||
            (lower.Contains("context deadline exceeded") && (lower.Contains("auth") || lower.Contains("token") || lower.Contains("oauth"))))
        {
            return new ClassifiedError(
                LocalDriveErrorCode.AuthenticationTimedOut,
                "Browser Sign-In Timed Out",
                "The browser sign-in did not finish before the timeout expired. Google may be waiting on a consent or error page in your browser.",
                "Check the browser tab for any Google error message (such as 403 org_internal or access_denied), resolve it, and click Retry Sign-In.",
                IsRetryable: true);
        }

        return null;
    }

    public static bool IsRetryableCode(LocalDriveErrorCode code) => code switch
    {
        LocalDriveErrorCode.AuthenticationTimedOut => true,
        LocalDriveErrorCode.AuthenticationAlreadyInProgress => true,
        LocalDriveErrorCode.GoogleOAuthAccessDenied => true,
        LocalDriveErrorCode.GoogleOAuthRateLimited => true,
        LocalDriveErrorCode.NetworkDisconnected => true,
        LocalDriveErrorCode.CloudApiRateLimited => true,
        LocalDriveErrorCode.MountProcessCrashed => true,
        LocalDriveErrorCode.UploadFailed => true,
        LocalDriveErrorCode.DownloadFailed => true,
        LocalDriveErrorCode.UnmountBlockedByOpenFiles => true,
        LocalDriveErrorCode.RcloneMissing => true,
        LocalDriveErrorCode.WinFspMissing => true,
        _ => false
    };
}
