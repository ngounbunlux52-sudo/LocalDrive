using System.Net.Http;
using System.Text.Json;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Validation;

namespace LocalDrive.Infrastructure.Accounts;

public sealed record SavedGoogleCredentialState(
    bool IsConfigured,
    string ClientId,
    bool HasClientSecret,
    GoogleCredentialFormatCheck FormatCheck,
    GoogleOAuthClientKind Kind,
    string ProjectNumber,
    string SourceFileName,
    DateTimeOffset? ImportedUtc,
    DateTimeOffset? LastValidatedUtc,
    GoogleCredentialProbeOutcome? LastValidationOutcome,
    string? LastValidationMessage);

/// <summary>
/// Stores the user's own Google Desktop OAuth client (Client ID + Secret) in the DPAPI-protected secret store.
/// Credentials are only ever changed by explicit user actions (import / manual save / reset); nothing is imported
/// automatically and invalid values are reported, never silently deleted.
/// </summary>
public sealed class GoogleOAuthCredentialService
{
    // Keys are shared with earlier LocalDrive versions so previously saved values are found (and validated) rather than lost.
    public const string ClientIdKey = "SavedProviderOAuthClientId_drive";
    public const string ClientSecretKey = "SavedProviderOAuthClientSecret_drive";
    public const string MetadataKey = "SavedProviderOAuthClientMeta_drive";

    private static readonly Uri TokenEndpoint = new("https://oauth2.googleapis.com/token");
    private readonly ISecretStore _secretStore;
    private readonly HttpClient _httpClient;

    public GoogleOAuthCredentialService(ISecretStore secretStore, HttpClient? httpClient = null)
    {
        _secretStore = secretStore;
        _httpClient = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
    }

    public SavedGoogleCredentialState LoadSaved()
    {
        var clientId = _secretStore.GetSecret(ClientIdKey)?.Trim() ?? string.Empty;
        var secret = _secretStore.GetSecret(ClientSecretKey)?.Trim() ?? string.Empty;
        var meta = LoadMetadata();
        var check = OAuthHelper.ValidateGoogleCredentialFormat(clientId, secret);

        return new SavedGoogleCredentialState(
            IsConfigured: !string.IsNullOrEmpty(clientId) || !string.IsNullOrEmpty(secret),
            ClientId: clientId,
            HasClientSecret: !string.IsNullOrEmpty(secret),
            FormatCheck: check,
            Kind: meta?.Kind ?? GoogleOAuthClientKind.Unknown,
            ProjectNumber: OAuthHelper.ExtractGoogleProjectNumber(clientId) ?? string.Empty,
            SourceFileName: meta?.SourceFileName ?? string.Empty,
            ImportedUtc: meta?.ImportedUtc,
            // A validation result only applies to the exact credentials it was produced for.
            LastValidatedUtc: meta?.ValidatedClientId == clientId ? meta?.LastValidatedUtc : null,
            LastValidationOutcome: meta?.ValidatedClientId == clientId ? meta?.LastValidationOutcome : null,
            LastValidationMessage: meta?.ValidatedClientId == clientId ? meta?.LastValidationMessage : null);
    }

    /// <summary>Returns the saved pair only when it passes format validation (never substitutes another client).</summary>
    public bool TryGetUsableCredentials(out string clientId, out string clientSecret)
    {
        clientId = _secretStore.GetSecret(ClientIdKey)?.Trim() ?? string.Empty;
        clientSecret = _secretStore.GetSecret(ClientSecretKey)?.Trim() ?? string.Empty;
        if (OAuthHelper.ValidateGoogleCredentialFormat(clientId, clientSecret).IsValid)
        {
            return true;
        }
        clientId = string.Empty;
        clientSecret = string.Empty;
        return false;
    }

    /// <summary>Reads and checks a user-selected credentials JSON file without saving it.</summary>
    public GoogleCredentialImportPreview PreviewJsonFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return GoogleCredentialImportPreview.Fail("The selected file does not exist.");
        }

        string jsonText;
        try
        {
            var info = new FileInfo(filePath);
            if (info.Length > 64 * 1024)
            {
                return GoogleCredentialImportPreview.Fail("The selected file is too large to be a Google OAuth client JSON file.");
            }
            jsonText = File.ReadAllText(filePath);
        }
        catch (Exception ex)
        {
            return GoogleCredentialImportPreview.Fail($"Could not read the selected file: {ex.Message}");
        }

        if (!OAuthHelper.TryParseGoogleCredentialsJson(jsonText, out var creds, out var error))
        {
            return GoogleCredentialImportPreview.Fail(error ?? "Invalid Google OAuth client JSON file.");
        }

        var format = OAuthHelper.ValidateGoogleCredentialFormat(creds.ClientId, creds.ClientSecret);
        if (!format.IsValid)
        {
            return GoogleCredentialImportPreview.Fail(string.Join(" ", format.Problems));
        }

        var warnings = new List<string>(format.Warnings);
        if (!creds.SupportsRcloneLoopbackRedirect)
        {
            warnings.Add($"This is a Web application client without {OAuthHelper.DefaultRcloneRedirectUri} in its redirect URIs. Google will show 'redirect_uri_mismatch'. Create a 'Desktop app' client instead.");
        }

        return new GoogleCredentialImportPreview(true, null, creds, Path.GetFileName(filePath), warnings);
    }

    public void Save(string clientId, string clientSecret, GoogleOAuthClientKind kind, string sourceFileName)
    {
        var check = OAuthHelper.ValidateGoogleCredentialFormat(clientId, clientSecret);
        if (!check.IsValid)
        {
            throw new ArgumentException(string.Join(" ", check.Problems));
        }

        _secretStore.SaveSecret(ClientIdKey, clientId.Trim());
        _secretStore.SaveSecret(ClientSecretKey, clientSecret.Trim());
        SaveMetadata(new CredentialMetadata
        {
            Kind = kind,
            SourceFileName = sourceFileName,
            ImportedUtc = DateTimeOffset.UtcNow
        });
    }

    public void Reset()
    {
        _secretStore.DeleteSecret(ClientIdKey);
        _secretStore.DeleteSecret(ClientSecretKey);
        _secretStore.DeleteSecret(MetadataKey);
    }

    /// <summary>
    /// Verifies the Client ID / Secret pair against Google's token endpoint using a deliberately invalid authorization code.
    /// This cannot detect Audience (Internal/External) or Test-user problems; Google only reports those in the browser.
    /// </summary>
    public async Task<GoogleCredentialProbeResult> ValidateOnlineAsync(string clientId, string clientSecret, CancellationToken ct = default)
    {
        var format = OAuthHelper.ValidateGoogleCredentialFormat(clientId, clientSecret);
        if (!format.IsValid)
        {
            return new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.SecretInvalid, string.Join(" ", format.Problems));
        }

        GoogleCredentialProbeResult result;
        try
        {
            using var content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = clientId.Trim(),
                ["client_secret"] = clientSecret.Trim(),
                ["code"] = "localdrive-credential-validation-probe",
                ["grant_type"] = "authorization_code",
                ["redirect_uri"] = OAuthHelper.DefaultRcloneRedirectUri
            });
            using var response = await _httpClient.PostAsync(TokenEndpoint, content, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            result = OAuthHelper.InterpretTokenEndpointProbe((int)response.StatusCode, body);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            result = new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.NetworkError, $"Could not reach Google to validate credentials: {ex.Message}");
        }

        RecordValidation(clientId.Trim(), result);
        return result;
    }

    public async Task<GoogleCredentialProbeResult> ValidateSavedOnlineAsync(CancellationToken ct = default)
    {
        var clientId = _secretStore.GetSecret(ClientIdKey)?.Trim() ?? string.Empty;
        var secret = _secretStore.GetSecret(ClientSecretKey)?.Trim() ?? string.Empty;
        return await ValidateOnlineAsync(clientId, secret, ct);
    }

    private void RecordValidation(string clientId, GoogleCredentialProbeResult result)
    {
        if (!string.Equals(_secretStore.GetSecret(ClientIdKey)?.Trim(), clientId, StringComparison.Ordinal))
        {
            return; // Only record results for the saved credentials.
        }

        var meta = LoadMetadata() ?? new CredentialMetadata();
        meta.ValidatedClientId = clientId;
        meta.LastValidatedUtc = DateTimeOffset.UtcNow;
        meta.LastValidationOutcome = result.Outcome;
        meta.LastValidationMessage = result.Message;
        SaveMetadata(meta);
    }

    private CredentialMetadata? LoadMetadata()
    {
        try
        {
            var json = _secretStore.GetSecret(MetadataKey);
            return string.IsNullOrWhiteSpace(json) ? null : JsonSerializer.Deserialize<CredentialMetadata>(json);
        }
        catch
        {
            return null;
        }
    }

    private void SaveMetadata(CredentialMetadata meta) =>
        _secretStore.SaveSecret(MetadataKey, JsonSerializer.Serialize(meta));

    private sealed class CredentialMetadata
    {
        public GoogleOAuthClientKind Kind { get; set; }
        public string SourceFileName { get; set; } = string.Empty;
        public DateTimeOffset? ImportedUtc { get; set; }
        public string? ValidatedClientId { get; set; }
        public DateTimeOffset? LastValidatedUtc { get; set; }
        public GoogleCredentialProbeOutcome? LastValidationOutcome { get; set; }
        public string? LastValidationMessage { get; set; }
    }
}

public sealed record GoogleCredentialImportPreview(
    bool IsValid,
    string? Error,
    GoogleOAuthCredentials? Credentials,
    string SourceFileName,
    IReadOnlyList<string> Warnings)
{
    public static GoogleCredentialImportPreview Fail(string error) =>
        new(false, error, null, string.Empty, Array.Empty<string>());
}
