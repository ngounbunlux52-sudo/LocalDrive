namespace LocalDrive.Core.Errors;

public enum LocalDriveErrorCode
{
    Unknown = 0,
    RcloneMissing,
    WinFspMissing,
    AuthenticationFailed,
    TokenExpired,
    CloudQuotaExceeded,
    InsufficientLocalDiskSpace,
    InvalidDriveLetter,
    DriveLetterInUse,
    NetworkDisconnected,
    CloudApiRateLimited,
    MountProcessCrashed,
    PermissionDenied,
    UploadFailed,
    DownloadFailed,
    UnsupportedWindowsFilename,
    UnmountBlockedByOpenFiles,
    StartupFailure,
    InvalidCacheDirectory,
    PendingUploadsBlockingUnmount,
    UpdateVerificationFailed,

    // Google / OAuth 2.0 sign-in specific failures (kept distinct so the UI never mislabels them)
    GoogleOAuthOrgInternal,
    GoogleOAuthAccessDenied,
    GoogleOAuthRateLimited,
    GoogleOAuthRedirectUriMismatch,
    OAuthInvalidClient,
    OAuthInvalidGrant,
    AuthenticationTimedOut,
    AuthenticationAlreadyInProgress,
    InvalidOAuthCredentials
}

public sealed class LocalDriveException : Exception
{
    public LocalDriveErrorCode ErrorCode { get; }
    public string UserFriendlyTitle { get; }
    public string RecoverySuggestion { get; }

    public LocalDriveException(
        LocalDriveErrorCode errorCode,
        string userFriendlyTitle,
        string message,
        string recoverySuggestion,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        UserFriendlyTitle = userFriendlyTitle;
        RecoverySuggestion = recoverySuggestion;
    }
}
