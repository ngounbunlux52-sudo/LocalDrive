using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using LocalDrive.Core.Validation;
using LocalDrive.Infrastructure.Accounts;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class DynamicOptionInput : ObservableObject
{
    public ProviderOptionField Field { get; }
    private string _value;
    private bool _isSecretVisible;

    public string Value
    {
        get => _value;
        set => SetProperty(ref _value, value);
    }

    public bool IsSecret => Field.IsSecret;

    public bool IsSecretVisible
    {
        get => _isSecretVisible;
        set
        {
            if (SetProperty(ref _isSecretVisible, value))
            {
                OnPropertyChanged(nameof(UseMaskedPasswordBox));
                OnPropertyChanged(nameof(UsePlainTextBox));
                OnPropertyChanged(nameof(SecretToggleLabel));
            }
        }
    }

    public bool UseMaskedPasswordBox => IsSecret && !IsSecretVisible;
    public bool UsePlainTextBox => !IsSecret || IsSecretVisible;
    public string SecretToggleLabel => IsSecretVisible ? "Hide" : "Show";

    public RelayCommand ToggleSecretVisibilityCommand { get; }

    public DynamicOptionInput(ProviderOptionField field)
    {
        Field = field;
        _value = field.DefaultValue ?? string.Empty;
        ToggleSecretVisibilityCommand = new RelayCommand(() => IsSecretVisible = !IsSecretVisible);
    }
}

public sealed class AddAccountViewModel : ObservableObject
{
    public static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(4);

    private const string SavedClientIdSecretKeyPrefix = "SavedProviderOAuthClientId_";
    private const string SavedClientSecretKeyPrefix = "SavedProviderOAuthClientSecret_";

    private readonly IAccountService _accountService;
    private readonly IMountManager _mountManager;
    private readonly IFileManagerService? _fileManagerService;
    private readonly ISecretStore _secretStore;
    private readonly GoogleOAuthCredentialService _googleCredentials;
    private readonly ModernDialogService _dialogs;
    private readonly ToastNotificationService _toasts;
    private readonly Action _onConnectedNavigateDrives;

    private CloudProviderDefinition _selectedProvider;
    private string _accountDisplayName = "My Google Drive";
    private string _defaultRootFolder = string.Empty;
    private bool _useDedicatedTestFolder;
    private bool _autoMountAfterConnect = true;
    private bool _useCustomOAuthClient;
    private bool _allowSharedOAuthClient;
    private string _customClientId = string.Empty;
    private string _customClientSecret = string.Empty;
    private bool _isGoogleOAuthReady;
    private string _googleCredentialBadgeText = "Not Configured";
    private string _googleCredentialSummaryText = "No Google Desktop OAuth credentials imported yet. Import the credentials JSON of your own 'Desktop app' OAuth client. (Personal Gmail accounts also require the app's Audience to be External with your Gmail added as a Test user; importing credentials does not change that.)";
    private string _googleValidationStatusText = string.Empty;
    private bool _isGoogleValidationHealthy;
    private bool _hasGoogleValidationWarning;
    private bool _isValidatingCredentials;
    private bool _showAdvancedOptions;
    private bool _showErrorGuide;
    private bool _showGoogleSetupSteps = true;
    private bool _useManualTokenPaste;
    private string _manualPastedToken = string.Empty;
    private bool _isConnecting;
    private string _statusProgressText = string.Empty;
    private string _oauthSignInUrl = string.Empty;
    private string _copyLinkButtonText = "Copy Sign-In Link";
    private string _connectionErrorTitle = string.Empty;
    private string _connectionErrorDetail = string.Empty;
    private string _connectionErrorFix = string.Empty;
    private bool _lastAttemptAutoOpenBrowser = true;
    private CancellationTokenSource? _connectCts;

    public event EventHandler<string>? SecretFieldSyncRequested;

    public ObservableCollection<CloudProviderDefinition> Providers { get; } = new();
    public ObservableCollection<DynamicOptionInput> DirectAdditionalInputs { get; } = new();
    public ObservableCollection<DynamicOptionInput> OptionalProviderInputs { get; } = new();
    public IReadOnlyList<OAuthBrowserErrorGuide> GoogleErrorGuides { get; }

    public CloudProviderDefinition SelectedProvider
    {
        get => _selectedProvider;
        set
        {
            if (SetProperty(ref _selectedProvider, value) && value is not null)
            {
                AccountDisplayName = $"My {value.DisplayName}";
                ClearConnectionError();
                RebuildDynamicFields(value);
                LoadSavedCustomOAuthForProvider(value);
                NotifyProviderComputedProperties();
            }
        }
    }

    public bool UsesBrowserOAuth
    {
        get
        {
            if (SelectedProvider?.UsesBrowserOAuth != true) return false;
            if (SelectedProvider.ProviderType == CloudProviderType.CustomRclone)
            {
                var oauthToggle = DirectAdditionalInputs.FirstOrDefault(i => i.Field.Key == "use_oauth_browser");
                if (oauthToggle is not null && string.Equals(oauthToggle.Value?.Trim(), "false", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }
            return true;
        }
    }
    public bool SupportsCustomOAuth => SelectedProvider?.SupportsCustomOAuthClient == true;
    public bool IsGoogleDriveSelected => SelectedProvider?.ProviderType == CloudProviderType.GoogleDrive;
    public bool NeedsOneTimeGoogleJsonImport => IsGoogleDriveSelected && !IsGoogleOAuthReady && !AllowSharedOAuthClient;
    public bool ShowGoogleReadyBadge => IsGoogleDriveSelected && IsGoogleOAuthReady;
    public bool ShowInteractiveOAuthButtons => UsesBrowserOAuth && !UseManualTokenPaste;
    public bool HasDirectAdditionalInputs => DirectAdditionalInputs.Count > 0;
    public bool HasOptionalProviderInputs => OptionalProviderInputs.Count > 0;
    public bool HasConnectionError => !string.IsNullOrWhiteSpace(ConnectionErrorTitle);
    public bool HasGoogleValidationStatus => !string.IsNullOrWhiteSpace(GoogleValidationStatusText);
    public string RedirectUriText => OAuthHelper.DefaultRcloneRedirectUri;

    public bool IsGoogleOAuthReady
    {
        get => _isGoogleOAuthReady;
        private set
        {
            if (SetProperty(ref _isGoogleOAuthReady, value))
            {
                OnPropertyChanged(nameof(NeedsOneTimeGoogleJsonImport));
                OnPropertyChanged(nameof(ShowGoogleReadyBadge));
                OnPropertyChanged(nameof(HasGoogleCredentialProblem));
                OnPropertyChanged(nameof(IsGoogleCredentialNeutral));
                // Keep the one-time Google Cloud setup steps out of the way once credentials are ready.
                ShowGoogleSetupSteps = !value;
            }
        }
    }

    /// <summary>Whether the one-time Google Cloud setup checklist is expanded (collapsed once credentials are ready).</summary>
    public bool ShowGoogleSetupSteps { get => _showGoogleSetupSteps; set => SetProperty(ref _showGoogleSetupSteps, value); }

    /// <summary>Saved Google credentials exist but are malformed (e.g. secret equals client ID).</summary>
    public bool HasGoogleCredentialProblem => IsGoogleDriveSelected && !IsGoogleOAuthReady &&
        (!string.IsNullOrWhiteSpace(_customClientId) || !string.IsNullOrWhiteSpace(_customClientSecret));

    /// <summary>No Google credentials saved yet (neutral "not configured" state).</summary>
    public bool IsGoogleCredentialNeutral => IsGoogleDriveSelected && !IsGoogleOAuthReady && !HasGoogleCredentialProblem;

    public string GoogleCredentialBadgeText { get => _googleCredentialBadgeText; private set => SetProperty(ref _googleCredentialBadgeText, value); }
    public string GoogleCredentialSummaryText { get => _googleCredentialSummaryText; private set => SetProperty(ref _googleCredentialSummaryText, value); }
    public string GoogleValidationStatusText
    {
        get => _googleValidationStatusText;
        private set
        {
            if (SetProperty(ref _googleValidationStatusText, value))
            {
                OnPropertyChanged(nameof(HasGoogleValidationStatus));
            }
        }
    }

    public bool IsGoogleValidationHealthy { get => _isGoogleValidationHealthy; private set => SetProperty(ref _isGoogleValidationHealthy, value); }
    public bool HasGoogleValidationWarning { get => _hasGoogleValidationWarning; private set => SetProperty(ref _hasGoogleValidationWarning, value); }
    public bool IsValidatingCredentials { get => _isValidatingCredentials; private set => SetProperty(ref _isValidatingCredentials, value); }

    public bool ShowAdvancedOptions { get => _showAdvancedOptions; set => SetProperty(ref _showAdvancedOptions, value); }
    public bool ShowErrorGuide { get => _showErrorGuide; set => SetProperty(ref _showErrorGuide, value); }
    public string AccountDisplayName { get => _accountDisplayName; set => SetProperty(ref _accountDisplayName, value); }
    public string DefaultRootFolder { get => _defaultRootFolder; set => SetProperty(ref _defaultRootFolder, value); }
    public bool UseDedicatedTestFolder { get => _useDedicatedTestFolder; set => SetProperty(ref _useDedicatedTestFolder, value); }
    public bool AutoMountAfterConnect { get => _autoMountAfterConnect; set => SetProperty(ref _autoMountAfterConnect, value); }
    public bool UseCustomOAuthClient { get => _useCustomOAuthClient; set => SetProperty(ref _useCustomOAuthClient, value); }

    public bool AllowSharedOAuthClient
    {
        get => _allowSharedOAuthClient;
        set
        {
            if (SetProperty(ref _allowSharedOAuthClient, value))
            {
                OnPropertyChanged(nameof(NeedsOneTimeGoogleJsonImport));
            }
        }
    }

    public string CustomClientId
    {
        get => _customClientId;
        set
        {
            if (SetProperty(ref _customClientId, value))
            {
                RefreshGoogleCredentialStateDisplay();
            }
        }
    }

    public string CustomClientSecret
    {
        get => _customClientSecret;
        set
        {
            if (SetProperty(ref _customClientSecret, value))
            {
                RefreshGoogleCredentialStateDisplay();
            }
        }
    }

    public bool UseManualTokenPaste
    {
        get => _useManualTokenPaste;
        set
        {
            if (SetProperty(ref _useManualTokenPaste, value))
            {
                OnPropertyChanged(nameof(ShowInteractiveOAuthButtons));
                OnPropertyChanged(nameof(PrimaryConnectButtonLabel));
            }
        }
    }

    public string ManualPastedToken { get => _manualPastedToken; set => SetProperty(ref _manualPastedToken, value); }

    public string PrimaryConnectButtonLabel =>
        UseManualTokenPaste
            ? "Connect Using Pasted Token"
            : UsesBrowserOAuth
                ? "Sign In via Browser"
                : "Connect Cloud Account";

    public bool IsConnecting { get => _isConnecting; private set => SetProperty(ref _isConnecting, value); }
    public string StatusProgressText { get => _statusProgressText; private set => SetProperty(ref _statusProgressText, value); }

    public string OAuthSignInUrl
    {
        get => _oauthSignInUrl;
        private set
        {
            if (SetProperty(ref _oauthSignInUrl, value))
            {
                OnPropertyChanged(nameof(HasOAuthSignInUrl));
            }
        }
    }

    public bool HasOAuthSignInUrl => !string.IsNullOrWhiteSpace(OAuthSignInUrl);
    public string CopyLinkButtonText { get => _copyLinkButtonText; private set => SetProperty(ref _copyLinkButtonText, value); }

    public string ConnectionErrorTitle
    {
        get => _connectionErrorTitle;
        private set
        {
            if (SetProperty(ref _connectionErrorTitle, value))
            {
                OnPropertyChanged(nameof(HasConnectionError));
            }
        }
    }

    public string ConnectionErrorDetail { get => _connectionErrorDetail; private set => SetProperty(ref _connectionErrorDetail, value); }
    public string ConnectionErrorFix { get => _connectionErrorFix; private set => SetProperty(ref _connectionErrorFix, value); }

    public AsyncRelayCommand ConnectAccountCommand { get; }
    public AsyncRelayCommand GenerateSignInLinkOnlyCommand { get; }
    public AsyncRelayCommand RetryConnectCommand { get; }
    public RelayCommand OpenGoogleDownloadJsonPageCommand { get; }
    public RelayCommand OpenGoogleAudiencePageCommand { get; }
    public RelayCommand OpenGoogleDriveApiPageCommand { get; }
    public RelayCommand ToggleErrorGuideCommand { get; }
    public AsyncRelayCommand ImportGoogleJsonCommand { get; }
    public AsyncRelayCommand ValidateGoogleCredentialsCommand { get; }
    public AsyncRelayCommand SaveManualGoogleCredentialsCommand { get; }
    public RelayCommand CopySignInUrlCommand { get; }
    public RelayCommand OpenSignInUrlInBrowserCommand { get; }
    public RelayCommand PasteTokenFromClipboardCommand { get; }
    public AsyncRelayCommand ClearSavedOAuthClientCommand { get; }
    public RelayCommand CancelConnectCommand { get; }

    public AddAccountViewModel(
        IAccountService accountService,
        IMountManager mountManager,
        ISecretStore secretStore,
        GoogleOAuthCredentialService googleCredentials,
        ModernDialogService dialogs,
        ToastNotificationService toasts,
        Action onConnectedNavigateDrives,
        IFileManagerService? fileManagerService = null)
    {
        _accountService = accountService;
        _mountManager = mountManager;
        _fileManagerService = fileManagerService;
        _secretStore = secretStore;
        _googleCredentials = googleCredentials;
        _dialogs = dialogs;
        _toasts = toasts;
        _onConnectedNavigateDrives = onConnectedNavigateDrives;

        GoogleErrorGuides = OAuthHelper.GoogleBrowserErrorGuides
            .Concat(new[]
            {
                new OAuthBrowserErrorGuide(
                    "Network Failure",
                    "\"Could not reach accounts.google.com / oauth2.googleapis.com\"",
                    "LocalDrive or your browser could not reach Google's OAuth servers due to offline DNS, proxy, or firewall.",
                    "Check internet/VPN connectivity, click Validate Credentials, then click Retry Sign-In."),
                new OAuthBrowserErrorGuide(
                    "Authentication Timeout",
                    "\"Browser Sign-In Timed Out (4 minutes)\"",
                    "No callback reached http://127.0.0.1:53682/ — usually because Google stopped on an error page (like 403 org_internal) or the browser tab was closed.",
                    "Check your browser tab for any Google error message above, fix it in Google Auth Platform, and click Retry Sign-In.")
            })
            .ToArray();

        foreach (var p in _accountService.GetSupportedProviders())
        {
            Providers.Add(p);
        }

        _selectedProvider = Providers[0];
        RebuildDynamicFields(_selectedProvider);
        // Strictly load ONLY previously explicitly saved DPAPI credentials — NEVER auto-import from Downloads!
        LoadSavedCustomOAuthForProvider(_selectedProvider);

        ConnectAccountCommand = new AsyncRelayCommand(() => StartConnectionAsync(autoOpenBrowser: true), () => !IsConnecting);
        GenerateSignInLinkOnlyCommand = new AsyncRelayCommand(() => StartConnectionAsync(autoOpenBrowser: false), () => !IsConnecting);
        RetryConnectCommand = new AsyncRelayCommand(() => StartConnectionAsync(autoOpenBrowser: _lastAttemptAutoOpenBrowser), () => !IsConnecting);
        OpenGoogleDownloadJsonPageCommand = new RelayCommand(OpenGoogleCreateDesktopClientPage);
        OpenGoogleAudiencePageCommand = new RelayCommand(OpenGoogleAudiencePage);
        OpenGoogleDriveApiPageCommand = new RelayCommand(OpenGoogleDriveApiPage);
        ToggleErrorGuideCommand = new RelayCommand(() => ShowErrorGuide = !ShowErrorGuide);
        ImportGoogleJsonCommand = new AsyncRelayCommand(ImportGoogleJsonExplicitAsync, onError: ex => _toasts.Error(ex));
        ValidateGoogleCredentialsCommand = new AsyncRelayCommand(ValidateGoogleCredentialsOnlineAsync, () => !IsValidatingCredentials, onError: ex => _toasts.Error(ex));
        SaveManualGoogleCredentialsCommand = new AsyncRelayCommand(SaveManualOAuthCredentialsAsync, onError: ex => _toasts.Error(ex));
        CopySignInUrlCommand = new RelayCommand(CopySignInUrlToClipboard);
        OpenSignInUrlInBrowserCommand = new RelayCommand(OpenSignInUrlInDefaultBrowser);
        PasteTokenFromClipboardCommand = new RelayCommand(() =>
        {
            if (Clipboard.ContainsText())
            {
                ManualPastedToken = Clipboard.GetText().Trim();
                _toasts.Info("Pasted from Clipboard", "Pasted OAuth token text from clipboard.");
            }
        });
        ClearSavedOAuthClientCommand = new AsyncRelayCommand(ClearSavedOAuthForCurrentProviderAsync, onError: ex => _toasts.Error(ex));
        CancelConnectCommand = new RelayCommand(() => _connectCts?.Cancel());
    }

    private void NotifyProviderComputedProperties()
    {
        OnPropertyChanged(nameof(UsesBrowserOAuth));
        OnPropertyChanged(nameof(SupportsCustomOAuth));
        OnPropertyChanged(nameof(IsGoogleDriveSelected));
        OnPropertyChanged(nameof(NeedsOneTimeGoogleJsonImport));
        OnPropertyChanged(nameof(ShowGoogleReadyBadge));
        OnPropertyChanged(nameof(ShowInteractiveOAuthButtons));
        OnPropertyChanged(nameof(HasDirectAdditionalInputs));
        OnPropertyChanged(nameof(HasOptionalProviderInputs));
        OnPropertyChanged(nameof(PrimaryConnectButtonLabel));
        OnPropertyChanged(nameof(HasGoogleCredentialProblem));
        OnPropertyChanged(nameof(IsGoogleCredentialNeutral));
    }

    private void RebuildDynamicFields(CloudProviderDefinition def)
    {
        DirectAdditionalInputs.Clear();
        OptionalProviderInputs.Clear();

        bool showAllDirectly = !def.UsesBrowserOAuth || def.ProviderType == CloudProviderType.CustomRclone;
        foreach (var f in def.AdditionalFields)
        {
            var input = new DynamicOptionInput(f);
            if (string.Equals(f.Key, "use_oauth_browser", StringComparison.OrdinalIgnoreCase))
            {
                input.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(DynamicOptionInput.Value))
                    {
                        OnPropertyChanged(nameof(UsesBrowserOAuth));
                        OnPropertyChanged(nameof(ShowInteractiveOAuthButtons));
                        OnPropertyChanged(nameof(PrimaryConnectButtonLabel));
                    }
                };
            }
            if (showAllDirectly || f.IsRequired)
            {
                DirectAdditionalInputs.Add(input);
            }
            else
            {
                OptionalProviderInputs.Add(input);
            }
        }
    }

    private void LoadSavedCustomOAuthForProvider(CloudProviderDefinition def)
    {
        GoogleValidationStatusText = string.Empty;
        IsGoogleValidationHealthy = false;
        HasGoogleValidationWarning = false;

        if (!def.SupportsCustomOAuthClient)
        {
            UseCustomOAuthClient = false;
            AllowSharedOAuthClient = false;
            SetCustomCredentialsSilently(string.Empty, string.Empty);
            IsGoogleOAuthReady = false;
            return;
        }

        if (def.ProviderType == CloudProviderType.GoogleDrive)
        {
            var saved = _googleCredentials.LoadSaved();
            var rawSecret = _secretStore.GetSecret(GoogleOAuthCredentialService.ClientSecretKey)?.Trim() ?? string.Empty;
            SetCustomCredentialsSilently(saved.ClientId, rawSecret);
            UseCustomOAuthClient = saved.IsConfigured;
            RefreshGoogleCredentialStateDisplay(saved);
            return;
        }

        var savedId = _secretStore.GetSecret(SavedClientIdSecretKeyPrefix + def.RcloneBackendType)?.Trim() ?? string.Empty;
        var savedSec = _secretStore.GetSecret(SavedClientSecretKeyPrefix + def.RcloneBackendType)?.Trim() ?? string.Empty;
        SetCustomCredentialsSilently(savedId, savedSec);
        UseCustomOAuthClient = !string.IsNullOrWhiteSpace(savedId) && !string.IsNullOrWhiteSpace(savedSec);
        IsGoogleOAuthReady = false;
    }

    private void SetCustomCredentialsSilently(string clientId, string clientSecret)
    {
        _customClientId = clientId;
        _customClientSecret = clientSecret;
        OnPropertyChanged(nameof(CustomClientId));
        OnPropertyChanged(nameof(CustomClientSecret));
        SecretFieldSyncRequested?.Invoke(this, clientSecret);
    }

    private void RefreshGoogleCredentialStateDisplay(SavedGoogleCredentialState? savedState = null)
    {
        if (!IsGoogleDriveSelected)
        {
            IsGoogleOAuthReady = false;
            NotifyGoogleCredentialStateFlags();
            return;
        }

        RefreshGoogleCredentialStateCore(savedState);
        NotifyGoogleCredentialStateFlags();
    }

    private void NotifyGoogleCredentialStateFlags()
    {
        OnPropertyChanged(nameof(HasGoogleCredentialProblem));
        OnPropertyChanged(nameof(IsGoogleCredentialNeutral));
        OnPropertyChanged(nameof(ShowGoogleReadyBadge));
    }

    private void RefreshGoogleCredentialStateCore(SavedGoogleCredentialState? savedState)
    {
        var saved = savedState ?? _googleCredentials.LoadSaved();
        var check = OAuthHelper.ValidateGoogleCredentialFormat(_customClientId, _customClientSecret);
        IsGoogleOAuthReady = check.IsValid;

        if (check.IsValid)
        {
            UseCustomOAuthClient = true;
            var maskedId = OAuthHelper.MaskClientId(_customClientId);
            var projNum = OAuthHelper.ExtractGoogleProjectNumber(_customClientId);
            var kindText = saved.Kind == GoogleOAuthClientKind.Desktop
                ? "Desktop App"
                : saved.Kind == GoogleOAuthClientKind.Web
                    ? "Web App (Warning: ensure redirect URI http://127.0.0.1:53682/)"
                    : "Custom OAuth Client";
            var srcPart = string.IsNullOrWhiteSpace(saved.SourceFileName) ? string.Empty : $" • Source: {saved.SourceFileName}";
            var projPart = string.IsNullOrWhiteSpace(projNum) ? string.Empty : $" • Project #{projNum}";

            GoogleCredentialBadgeText = saved.Kind == GoogleOAuthClientKind.Web
                ? "⚠ Web client"
                : "✓ Ready";
            GoogleCredentialSummaryText = $"{maskedId} · {kindText}{projPart}{srcPart} · Encrypted with Windows DPAPI";

            if (saved.LastValidationOutcome.HasValue && saved.LastValidatedUtc.HasValue)
            {
                IsGoogleValidationHealthy = saved.LastValidationOutcome == GoogleCredentialProbeOutcome.Valid;
                HasGoogleValidationWarning = !IsGoogleValidationHealthy;
                GoogleValidationStatusText = $"{saved.LastValidationMessage} (Checked {saved.LastValidatedUtc.Value.ToLocalTime():yyyy-MM-dd HH:mm})";
            }
            else if (saved.Kind == GoogleOAuthClientKind.Web)
            {
                IsGoogleValidationHealthy = false;
                HasGoogleValidationWarning = true;
                GoogleValidationStatusText = "Web application clients often fail with 400 redirect_uri_mismatch unless http://127.0.0.1:53682/ is registered. Prefer a Desktop app client.";
            }
            else if (check.Warnings.Count > 0)
            {
                IsGoogleValidationHealthy = false;
                HasGoogleValidationWarning = true;
                GoogleValidationStatusText = string.Join(" ", check.Warnings);
            }
        }
        else if (!string.IsNullOrWhiteSpace(_customClientId) || !string.IsNullOrWhiteSpace(_customClientSecret))
        {
            GoogleCredentialBadgeText = "✗ Invalid";
            GoogleCredentialSummaryText = string.Join(" ", check.Problems);
            IsGoogleValidationHealthy = false;
            HasGoogleValidationWarning = false;
            GoogleValidationStatusText = string.Empty;
        }
        else
        {
            GoogleCredentialBadgeText = "Not set up";
            GoogleCredentialSummaryText = "Import the credentials JSON of your own Google 'Desktop app' OAuth client to sign in.";
            IsGoogleValidationHealthy = false;
            HasGoogleValidationWarning = false;
            GoogleValidationStatusText = string.Empty;
        }
    }

    private string BuildGoogleConsoleUrl(string basePath)
    {
        var projNum = OAuthHelper.ExtractGoogleProjectNumber(_customClientId);
        return !string.IsNullOrWhiteSpace(projNum)
            ? $"{basePath}?project={projNum}"
            : basePath;
    }

    private void OpenGoogleCreateDesktopClientPage()
    {
        var url = BuildGoogleConsoleUrl("https://console.cloud.google.com/auth/clients");
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private void OpenGoogleAudiencePage()
    {
        var url = BuildGoogleConsoleUrl("https://console.cloud.google.com/auth/audience");
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    private void OpenGoogleDriveApiPage()
    {
        var url = BuildGoogleConsoleUrl("https://console.cloud.google.com/apis/library/drive.googleapis.com");
        Process.Start(new ProcessStartInfo { FileName = url, UseShellExecute = true });
    }

    /// <summary>
    /// Strictly explicit file selection + preview confirmation. Never silently reads Downloads!
    /// </summary>
    private async Task ImportGoogleJsonExplicitAsync()
    {
        var downloadsDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var dlg = new OpenFileDialog
        {
            Title = "Select Google Desktop OAuth Credentials JSON (client_secret_*.json)",
            Filter = "Google OAuth JSON (*.json)|*.json|All Files (*.*)|*.*",
            InitialDirectory = Directory.Exists(downloadsDir)
                ? downloadsDir
                : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        if (dlg.ShowDialog() != true)
        {
            return;
        }

        var preview = _googleCredentials.PreviewJsonFile(dlg.FileName);
        if (!preview.IsValid || preview.Credentials is null)
        {
            _toasts.Warning("Invalid Google Credentials JSON", preview.Error ?? "Could not parse the selected file.");
            return;
        }

        var creds = preview.Credentials;
        var kindLabel = creds.Kind == GoogleOAuthClientKind.Desktop ? "Desktop app (Recommended)" : "Web application";
        var projectText = string.IsNullOrWhiteSpace(creds.ProjectId)
            ? (OAuthHelper.ExtractGoogleProjectNumber(creds.ClientId) ?? "Unknown")
            : creds.ProjectId;
        var warnBlock = preview.Warnings.Count > 0
            ? "\n\n⚠ WARNINGS:\n• " + string.Join("\n• ", preview.Warnings)
            : string.Empty;

        var confirmed = await _dialogs.ConfirmAsync(
            "Confirm Google OAuth Credentials Import",
            $"File: {preview.SourceFileName}\n" +
            $"Client Type: {kindLabel}\n" +
            $"Google Project: {projectText}\n" +
            $"Client ID: {OAuthHelper.MaskClientId(creds.ClientId)}\n\n" +
            "Save these credentials securely in Windows DPAPI storage? " +
            "(Reminder: If this project is in a Google Workspace org and shows '403 org_internal' for personal Gmail, set Audience to External > Testing + add your Gmail under Test users in Google Auth Platform.)" +
            warnBlock,
            confirmText: "Save Credentials",
            cancelText: "Cancel",
            isDangerous: preview.Warnings.Count > 0);

        if (!confirmed) return;

        _googleCredentials.Save(creds.ClientId, creds.ClientSecret, creds.Kind, preview.SourceFileName);
        SetCustomCredentialsSilently(creds.ClientId, creds.ClientSecret);
        UseCustomOAuthClient = true;
        AllowSharedOAuthClient = false;
        ClearConnectionError();
        RefreshGoogleCredentialStateDisplay();

        _toasts.Success("Google OAuth Credentials Saved", $"Imported '{preview.SourceFileName}' securely into Windows DPAPI vault.");
    }

    private async Task ValidateGoogleCredentialsOnlineAsync()
    {
        if (!IsGoogleDriveSelected) return;

        var check = OAuthHelper.ValidateGoogleCredentialFormat(_customClientId, _customClientSecret);
        if (!check.IsValid)
        {
            IsGoogleValidationHealthy = false;
            HasGoogleValidationWarning = true;
            GoogleValidationStatusText = string.Join(" ", check.Problems);
            _toasts.Warning("Credential Format Error", GoogleValidationStatusText);
            return;
        }

        IsValidatingCredentials = true;
        GoogleValidationStatusText = "Verifying Client ID & Secret against oauth2.googleapis.com...";
        try
        {
            var result = await _googleCredentials.ValidateOnlineAsync(_customClientId, _customClientSecret);
            IsGoogleValidationHealthy = result.IsValid;
            HasGoogleValidationWarning = !result.IsValid;
            GoogleValidationStatusText = result.IsValid
                ? $"{result.Message} (Note: Google checks Audience/Internal-only & Test users only in your browser during sign-in.)"
                : result.Message;

            if (result.IsValid)
            {
                _toasts.Success("Credentials Validated", result.Message);
            }
            else
            {
                _toasts.Warning("Credential Validation Issue", result.Message);
            }
        }
        finally
        {
            IsValidatingCredentials = false;
        }
    }

    private async Task SaveManualOAuthCredentialsAsync()
    {
        if (SelectedProvider is null || !SelectedProvider.SupportsCustomOAuthClient) return;

        if (IsGoogleDriveSelected)
        {
            var check = OAuthHelper.ValidateGoogleCredentialFormat(_customClientId, _customClientSecret);
            if (!check.IsValid)
            {
                _toasts.Warning("Invalid Credentials", string.Join(" ", check.Problems));
                return;
            }

            _googleCredentials.Save(_customClientId.Trim(), _customClientSecret.Trim(), GoogleOAuthClientKind.Desktop, "Manual Entry");
            UseCustomOAuthClient = true;
            RefreshGoogleCredentialStateDisplay();
            _toasts.Success("Credentials Saved", "Saved Google OAuth Client ID and Secret securely via Windows DPAPI.");
            return;
        }

        if (string.IsNullOrWhiteSpace(_customClientId) || string.IsNullOrWhiteSpace(_customClientSecret))
        {
            _toasts.Warning("Missing Fields", "Enter both Client ID and Client Secret to save custom OAuth credentials.");
            return;
        }

        _secretStore.SaveSecret(SavedClientIdSecretKeyPrefix + SelectedProvider.RcloneBackendType, _customClientId.Trim());
        _secretStore.SaveSecret(SavedClientSecretKeyPrefix + SelectedProvider.RcloneBackendType, _customClientSecret.Trim());
        UseCustomOAuthClient = true;
        _toasts.Success("Credentials Saved", $"Saved custom OAuth credentials for {SelectedProvider.DisplayName}.");
        await Task.CompletedTask;
    }

    private async Task ClearSavedOAuthForCurrentProviderAsync()
    {
        if (SelectedProvider is null) return;

        var confirmed = await _dialogs.ConfirmAsync(
            "Reset Saved OAuth Credentials?",
            $"Remove the saved OAuth Client ID and Client Secret for {SelectedProvider.DisplayName} from Windows DPAPI storage?\n\n" +
            "Your already-connected cloud drives will NOT be disconnected, and you can immediately import a fresh Desktop credentials JSON.",
            confirmText: "Reset Credentials",
            cancelText: "Keep Saved",
            isDangerous: true);

        if (!confirmed) return;

        if (IsGoogleDriveSelected)
        {
            _googleCredentials.Reset();
        }
        else
        {
            _secretStore.DeleteSecret(SavedClientIdSecretKeyPrefix + SelectedProvider.RcloneBackendType);
            _secretStore.DeleteSecret(SavedClientSecretKeyPrefix + SelectedProvider.RcloneBackendType);
        }

        SetCustomCredentialsSilently(string.Empty, string.Empty);
        UseCustomOAuthClient = false;
        AllowSharedOAuthClient = false;
        GoogleValidationStatusText = string.Empty;
        IsGoogleValidationHealthy = false;
        HasGoogleValidationWarning = false;
        ClearConnectionError();
        RefreshGoogleCredentialStateDisplay();
        _toasts.Info("OAuth Credentials Reset", $"Cleared saved OAuth credentials for {SelectedProvider.DisplayName}.");
    }

    private void ClearConnectionError()
    {
        ConnectionErrorTitle = string.Empty;
        ConnectionErrorDetail = string.Empty;
        ConnectionErrorFix = string.Empty;
    }

    private async Task StartConnectionAsync(bool autoOpenBrowser)
    {
        _lastAttemptAutoOpenBrowser = autoOpenBrowser;
        ClearConnectionError();

        if (string.IsNullOrWhiteSpace(AccountDisplayName))
        {
            _toasts.Warning("Name Required", "Please enter an account name (e.g., 'Personal Google Drive' or 'Work OneDrive').");
            return;
        }

        if (IsGoogleDriveSelected && !UseManualTokenPaste)
        {
            if (UseCustomOAuthClient && (!string.IsNullOrWhiteSpace(CustomClientId) || !string.IsNullOrWhiteSpace(CustomClientSecret)))
            {
                var format = OAuthHelper.ValidateGoogleCredentialFormat(CustomClientId, CustomClientSecret);
                if (!format.IsValid)
                {
                    var msg = string.Join(" ", format.Problems);
                    ConnectionErrorTitle = "Google OAuth Credentials Need Attention";
                    ConnectionErrorDetail = msg;
                    ConnectionErrorFix = "Click 'Import Credentials JSON...' and choose a Google 'Desktop app' client_secret_*.json file.";
                    _toasts.Warning("Invalid Google Credentials", msg);
                    return;
                }

                // Persist manually entered credentials only after confirming a replacement of different saved ones.
                if (!_googleCredentials.TryGetUsableCredentials(out var savedId, out var savedSec) ||
                    savedId != CustomClientId.Trim() || savedSec != CustomClientSecret.Trim())
                {
                    var prev = _googleCredentials.LoadSaved();
                    if (prev.IsConfigured && !string.Equals(prev.ClientId, CustomClientId.Trim(), StringComparison.Ordinal))
                    {
                        var replace = await _dialogs.ConfirmAsync(
                            "Replace Saved Google Credentials?",
                            $"Saved client: {OAuthHelper.MaskClientId(prev.ClientId)}\nEntered client: {OAuthHelper.MaskClientId(CustomClientId)}\n\nReplace the saved credentials with the entered ones?",
                            confirmText: "Replace",
                            cancelText: "Cancel");
                        if (!replace) return;
                    }

                    _googleCredentials.Save(
                        CustomClientId.Trim(),
                        CustomClientSecret.Trim(),
                        prev.Kind == GoogleOAuthClientKind.Unknown ? GoogleOAuthClientKind.Desktop : prev.Kind,
                        string.IsNullOrWhiteSpace(prev.SourceFileName) ? "Manual Entry" : prev.SourceFileName);
                    RefreshGoogleCredentialStateDisplay();
                }

                // Validate the Client ID / Secret with Google before opening the browser, so a wrong secret is
                // reported now instead of after the user has signed in.
                IsValidatingCredentials = true;
                GoogleCredentialProbeResult probe;
                try
                {
                    probe = await _googleCredentials.ValidateOnlineAsync(CustomClientId.Trim(), CustomClientSecret.Trim());
                }
                finally
                {
                    IsValidatingCredentials = false;
                }
                RefreshGoogleCredentialStateDisplay();

                if (probe.Outcome is GoogleCredentialProbeOutcome.SecretInvalid or GoogleCredentialProbeOutcome.ClientNotFound)
                {
                    ConnectionErrorTitle = "Google Rejected These OAuth Credentials";
                    ConnectionErrorDetail = probe.Message;
                    ConnectionErrorFix = "Import the 'Desktop app' credentials JSON again (Google Auth Platform > Clients > your client > Download JSON).";
                    _toasts.Warning(ConnectionErrorTitle, probe.Message);
                    return;
                }
                if (probe.Outcome == GoogleCredentialProbeOutcome.NetworkError)
                {
                    _toasts.Warning("Could Not Validate Credentials", probe.Message);
                }
            }
            else if (!AllowSharedOAuthClient)
            {
                ConnectionErrorTitle = "Google Desktop OAuth Credentials Required";
                ConnectionErrorDetail = "Import your Google 'Desktop app' credentials JSON before signing in. LocalDrive will not silently fall back to another OAuth client or auto-import from Downloads.";
                ConnectionErrorFix = "Click 'Import Credentials JSON...' above (or opt in to rclone's shared client under Advanced Options).";
                _toasts.Warning(ConnectionErrorTitle, ConnectionErrorDetail);
                return;
            }
        }
        else if (UseCustomOAuthClient && !string.IsNullOrWhiteSpace(CustomClientId))
        {
            _secretStore.SaveSecret(SavedClientIdSecretKeyPrefix + SelectedProvider.RcloneBackendType, CustomClientId.Trim());
            if (!string.IsNullOrWhiteSpace(CustomClientSecret))
            {
                _secretStore.SaveSecret(SavedClientSecretKeyPrefix + SelectedProvider.RcloneBackendType, CustomClientSecret.Trim());
            }
        }

        if (UseManualTokenPaste && string.IsNullOrWhiteSpace(ManualPastedToken))
        {
            _toasts.Warning("Token Required", "Paste your OAuth token JSON or `rclone authorize` token blob first.");
            return;
        }

        var allInputs = DirectAdditionalInputs.Concat(OptionalProviderInputs).ToList();
        foreach (var input in allInputs)
        {
            if (input.Field.IsRequired && string.IsNullOrWhiteSpace(input.Value))
            {
                _toasts.Warning("Required Field Missing", $"Please fill in '{input.Field.Label}'.");
                return;
            }
        }

        _connectCts = new CancellationTokenSource();
        var userCts = _connectCts;
        using var timeoutCts = new CancellationTokenSource(SignInTimeout);
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(userCts.Token, timeoutCts.Token);
        IsConnecting = true;
        OAuthSignInUrl = string.Empty;
        CopyLinkButtonText = "Copy Sign-In Link";

        StatusProgressText = UseManualTokenPaste
            ? $"Verifying pasted token for {SelectedProvider.DisplayName}..."
            : !autoOpenBrowser
                ? $"Generating copy-paste sign-in link for {SelectedProvider.DisplayName} (timeout: {(int)SignInTimeout.TotalMinutes} min)..."
                : $"Waiting for browser sign-in for {SelectedProvider.DisplayName} (timeout: {(int)SignInTimeout.TotalMinutes} min)...";

        try
        {
            var extraDict = allInputs
                .Where(i => !string.IsNullOrWhiteSpace(i.Value))
                .ToDictionary(i => i.Field.Key, i => i.Value.Trim(), StringComparer.OrdinalIgnoreCase);

            bool passCustomOAuth = UseCustomOAuthClient && !string.IsNullOrWhiteSpace(CustomClientId) && !string.IsNullOrWhiteSpace(CustomClientSecret);

            var account = await _accountService.ConnectAccountAsync(
                SelectedProvider.ProviderType,
                AccountDisplayName.Trim(),
                DefaultRootFolder,
                UseDedicatedTestFolder,
                passCustomOAuth ? CustomClientId : null,
                passCustomOAuth ? CustomClientSecret : null,
                extraDict,
                ct: linkedCts.Token,
                autoOpenBrowser: autoOpenBrowser,
                manualPastedOAuthToken: UseManualTokenPaste ? ManualPastedToken : null,
                onOAuthSignInUrlReady: url =>
                {
                    Application.Current?.Dispatcher.InvokeAsync(() =>
                    {
                        OAuthSignInUrl = url;
                        if (!autoOpenBrowser)
                        {
                            TrySetClipboard(url);
                            CopyLinkButtonText = "Copied Link!";
                            StatusProgressText = "Link copied! Paste (Ctrl+V) into your browser to sign in.";
                            _toasts.Success("Sign-In Link Copied", "Paste the copied link into your browser to complete sign-in.");
                        }
                        else
                        {
                            StatusProgressText = "Approve access in your default browser — or copy the sign-in link below. If Google shows Error 403, expand 'Google OAuth Troubleshooting Guide'.";
                        }
                    });
                },
                allowSharedOAuthClient: AllowSharedOAuthClient);

            var mountCfg = await _mountManager.GetOrCreateConfigurationAsync(account, CancellationToken.None);
            ManualPastedToken = string.Empty;
            OAuthSignInUrl = string.Empty;
            ClearConnectionError();

            if (AutoMountAfterConnect)
            {
                try
                {
                    StatusProgressText = $"Mounting '{account.DisplayName}' on {mountCfg.DriveColon}...";
                    var mountedState = await _mountManager.MountAsync(account.Id, CancellationToken.None);
                    if (mountedState.Status == MountStatus.Mounted)
                    {
                        StatusProgressText = $"Connected and mounted '{account.DisplayName}' ({mountCfg.DriveColon}).";
                        _toasts.Success("Virtual Drive Mounted", $"'{account.DisplayName}' is live in Windows File Explorer at {mountCfg.DriveColon}.");
                        try { _fileManagerService?.OpenMountedDriveInExplorer(mountCfg.DriveLetter); } catch { }
                    }
                    else
                    {
                        StatusProgressText = $"Connected '{account.DisplayName}' ({mountCfg.DriveColon}).";
                        _toasts.Success("Cloud Account Connected", $"'{account.DisplayName}' is ready to mount on drive {mountCfg.DriveColon}.");
                    }
                }
                catch (Exception mountEx)
                {
                    StatusProgressText = $"Connected '{account.DisplayName}' ({mountCfg.DriveColon}).";
                    _toasts.Success("Cloud Account Connected", $"'{account.DisplayName}' is saved on {mountCfg.DriveColon}.");
                    _toasts.Warning("Auto-Mount Deferred", $"Account connected, but mount did not start yet: {mountEx.Message}");
                }
            }
            else
            {
                StatusProgressText = $"Connected '{account.DisplayName}' ({mountCfg.DriveColon}).";
                _toasts.Success("Cloud Account Connected", $"'{account.DisplayName}' is ready to mount on drive {mountCfg.DriveColon}.");
            }

            // Prepare next distinct name automatically so connecting a second Gmail account works right away
            await EnsureUniqueDisplayNameAsync($"My {SelectedProvider.DisplayName}");
            _onConnectedNavigateDrives();
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !userCts.IsCancellationRequested)
        {
            OAuthSignInUrl = string.Empty;
            ConnectionErrorTitle = "Sign-In Timed Out";
            ConnectionErrorDetail = $"LocalDrive did not receive a response from the browser within {(int)SignInTimeout.TotalMinutes} minutes. No account was added.";
            ConnectionErrorFix = IsGoogleDriveSelected
                ? "If Google showed an error page instead of the consent screen, look up its error code under 'Google error codes' below (LocalDrive cannot see browser-only errors). Then click Retry Sign-In."
                : "Complete the sign-in in your browser, then click Retry Sign-In.";
            StatusProgressText = "Sign-in timed out.";
        }
        catch (OperationCanceledException)
        {
            OAuthSignInUrl = string.Empty;
            StatusProgressText = "Sign-in canceled.";
            _toasts.Info("Sign-In Canceled", "Browser authentication was canceled cleanly. You can retry anytime.");
        }
        catch (Exception ex)
        {
            OAuthSignInUrl = string.Empty;
            var classified = ErrorClassifier.Classify(ex);
            ConnectionErrorTitle = classified.Title;
            ConnectionErrorDetail = classified.Explanation;
            ConnectionErrorFix = classified.RecoveryAction;
            StatusProgressText = $"Connection failed: {classified.Title}";
            _toasts.Error(ex, "Account Sign-In Failed");
        }
        finally
        {
            IsConnecting = false;
            if (ReferenceEquals(_connectCts, userCts))
            {
                _connectCts = null;
            }
            userCts.Dispose();
        }
    }

    /// <summary>
    /// Selects Google Drive, assigns a distinct display name if needed, and starts browser sign-in right away.
    /// </summary>
    public async Task StartQuickGoogleSignInAsync()
    {
        if (IsConnecting) return;

        var googleProvider = Providers.FirstOrDefault(p => p.ProviderType == CloudProviderType.GoogleDrive);
        if (googleProvider is not null && !ReferenceEquals(SelectedProvider, googleProvider))
        {
            SelectedProvider = googleProvider;
        }
        else if (googleProvider is not null)
        {
            LoadSavedCustomOAuthForProvider(googleProvider);
        }

        await EnsureUniqueDisplayNameAsync("My Google Drive");
        await StartConnectionAsync(autoOpenBrowser: true);
    }

    private async Task EnsureUniqueDisplayNameAsync(string baseName)
    {
        var accounts = await _accountService.GetAccountsAsync();
        var existingNames = accounts.Select(a => a.DisplayName.Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var current = string.IsNullOrWhiteSpace(AccountDisplayName) ? baseName : AccountDisplayName.Trim();
        if (!existingNames.Contains(current))
        {
            AccountDisplayName = current;
            return;
        }

        for (int i = 2; i <= 99; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!existingNames.Contains(candidate))
            {
                AccountDisplayName = candidate;
                return;
            }
        }
    }

    private void CopySignInUrlToClipboard()
    {
        if (string.IsNullOrWhiteSpace(OAuthSignInUrl)) return;
        TrySetClipboard(OAuthSignInUrl);
        CopyLinkButtonText = "Copied Link!";
        _toasts.Success("Sign-In Link Copied", "Paste this URL into any browser window on this PC to sign in.");
    }

    private void OpenSignInUrlInDefaultBrowser()
    {
        if (string.IsNullOrWhiteSpace(OAuthSignInUrl)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = OAuthSignInUrl,
            UseShellExecute = true
        });
    }

    private static void TrySetClipboard(string text)
    {
        try
        {
            Clipboard.SetDataObject(text, copy: true);
        }
        catch
        {
            // Ignore transient Windows clipboard lock
        }
    }
}
