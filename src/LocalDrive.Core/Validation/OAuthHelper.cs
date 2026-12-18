using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace LocalDrive.Core.Validation;

public static class OAuthHelper
{
    public const string DefaultRcloneRedirectUri = "http://127.0.0.1:53682/";

    private static readonly Regex SignInUrlRegex = new(
        @"https?://(?:127\.0\.0\.1|localhost):\d+/auth\?[^\s""'<>]+|(?<=go to the following link:\s*)(https?://[^\s""'<>]+)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex RcloneAuthorizeCmdRegex = new(
        @"rclone\s+authorize\s+""([^""]+)""(?:\s+""([^""]+)"")?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? TryExtractSignInUrl(string? logLine)
    {
        if (string.IsNullOrWhiteSpace(logLine))
        {
            return null;
        }

        var match = SignInUrlRegex.Match(logLine);
        if (!match.Success)
        {
            return null;
        }

        var url = match.Groups.Count > 1 && match.Groups[1].Success
            ? match.Groups[1].Value
            : match.Value;

        return url.Trim().TrimEnd('"', '\'', '.', ',');
    }

    public static bool TryExtractRcloneAuthorizeCommandArgs(
        string? optionHelpText,
        out string backendName,
        out string? base64ConfigBlob)
    {
        backendName = string.Empty;
        base64ConfigBlob = null;

        if (string.IsNullOrWhiteSpace(optionHelpText))
        {
            return false;
        }

        var match = RcloneAuthorizeCmdRegex.Match(optionHelpText);
        if (!match.Success)
        {
            return false;
        }

        backendName = match.Groups[1].Value.Trim();
        if (match.Groups.Count > 2 && match.Groups[2].Success && !string.IsNullOrWhiteSpace(match.Groups[2].Value))
        {
            base64ConfigBlob = match.Groups[2].Value.Trim();
        }
        return !string.IsNullOrWhiteSpace(backendName);
    }

    public static string ExtractAuthorizeOutputBlob(string? authorizeStdout)
    {
        if (string.IsNullOrWhiteSpace(authorizeStdout))
        {
            return string.Empty;
        }

        var candidate = authorizeStdout;
        var startArrow = candidate.IndexOf("--->", StringComparison.Ordinal);
        if (startArrow >= 0)
        {
            candidate = candidate[(startArrow + 4)..];
        }
        var endArrow = candidate.IndexOf("<---", StringComparison.Ordinal);
        if (endArrow >= 0)
        {
            candidate = candidate[..endArrow];
        }

        return candidate.Trim();
    }

    /// <summary>
    /// Accepts raw OAuth token JSON, `rclone authorize` base64 blobs, or text wrapped in `---> ... <---End paste`
    /// and normalizes it into the exact `{"access_token":...}` JSON expected by Rclone's `token` config option.
    /// </summary>
    public static bool TryNormalizePastedOAuthToken(
        string? rawPaste,
        out string normalizedTokenJson,
        out string? errorMessage)
    {
        normalizedTokenJson = string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(rawPaste))
        {
            errorMessage = "Pasted OAuth token cannot be empty.";
            return false;
        }

        var candidate = ExtractAuthorizeOutputBlob(rawPaste);
        if (string.IsNullOrWhiteSpace(candidate))
        {
            errorMessage = "Pasted OAuth token cannot be empty.";
            return false;
        }

        // Case 1: Direct JSON object
        if (candidate.StartsWith('{'))
        {
            if (TryUnwrapTokenJson(candidate, out normalizedTokenJson))
            {
                return true;
            }
            errorMessage = "The pasted JSON does not contain a valid OAuth 'access_token' or 'refresh_token'.";
            return false;
        }

        // Case 2: Base64-encoded JSON blob produced by `rclone authorize`
        var compactBase64 = Regex.Replace(candidate, @"\s+", string.Empty);
        int mod = compactBase64.Length % 4;
        if (mod == 2) compactBase64 += "==";
        else if (mod == 3) compactBase64 += "=";

        try
        {
            var decodedBytes = Convert.FromBase64String(compactBase64);
            var decodedText = Encoding.UTF8.GetString(decodedBytes).Trim();
            if (decodedText.StartsWith('{') && TryUnwrapTokenJson(decodedText, out normalizedTokenJson))
            {
                return true;
            }
        }
        catch
        {
            // Fall through to helpful error
        }

        errorMessage = "Unrecognized token format. Paste either valid OAuth token JSON ({\"access_token\":...}) or the full output blob from `rclone authorize`.";
        return false;
    }

    private static bool TryUnwrapTokenJson(string jsonText, out string unwrappedTokenJson)
    {
        unwrappedTokenJson = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (HasOAuthTokenFields(root))
            {
                unwrappedTokenJson = root.GetRawText();
                return true;
            }

            // `rclone authorize` base64 blobs decode to `{"token":"{\"access_token\":...}"}`
            if (root.TryGetProperty("token", out var tokenProp))
            {
                if (tokenProp.ValueKind == JsonValueKind.String)
                {
                    var innerStr = tokenProp.GetString();
                    if (!string.IsNullOrWhiteSpace(innerStr) && innerStr.TrimStart().StartsWith('{'))
                    {
                        using var innerDoc = JsonDocument.Parse(innerStr);
                        if (HasOAuthTokenFields(innerDoc.RootElement))
                        {
                            unwrappedTokenJson = innerDoc.RootElement.GetRawText();
                            return true;
                        }
                    }
                }
                else if (tokenProp.ValueKind == JsonValueKind.Object && HasOAuthTokenFields(tokenProp))
                {
                    unwrappedTokenJson = tokenProp.GetRawText();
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

    private static bool HasOAuthTokenFields(JsonElement obj) =>
        (obj.TryGetProperty("access_token", out var at) && !string.IsNullOrWhiteSpace(at.GetString())) ||
        (obj.TryGetProperty("refresh_token", out var rt) && !string.IsNullOrWhiteSpace(rt.GetString()));

    /// <summary>
    /// Parses a downloaded Google Cloud `client_secret_*.json` OAuth client file (`{"installed":{...}}` or `{"web":{...}}`).
    /// </summary>
    public static bool TryParseGoogleClientSecretJson(
        string? jsonContent,
        out string clientId,
        out string clientSecret,
        out string? errorMessage)
    {
        clientId = string.Empty;
        clientSecret = string.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            errorMessage = "JSON file is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;
            JsonElement section = root;

            if (root.TryGetProperty("installed", out var inst) && inst.ValueKind == JsonValueKind.Object)
            {
                section = inst;
            }
            else if (root.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
            {
                section = web;
            }

            if (section.TryGetProperty("client_id", out var cidProp))
            {
                clientId = cidProp.GetString()?.Trim() ?? string.Empty;
            }
            if (section.TryGetProperty("client_secret", out var secProp))
            {
                clientSecret = secProp.GetString()?.Trim() ?? string.Empty;
            }

            if (string.IsNullOrWhiteSpace(clientId))
            {
                errorMessage = "JSON file does not contain a 'client_id'.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(clientSecret) || clientSecret.Contains('*'))
            {
                errorMessage = "This JSON file does not include an unmasked 'client_secret'. Click 'Download JSON' right when creating a new Desktop client (or after clicking '+ Add secret').";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"Invalid Google OAuth JSON file: {ex.Message}";
            return false;
        }
    }

    // ---------------------------------------------------------------------------------------------
    // Google OAuth client credential parsing, validation and diagnostics
    // ---------------------------------------------------------------------------------------------

    private static readonly Regex GoogleClientIdRegex = new(
        @"^(?<project>\d{6,})-[a-z0-9]+\.apps\.googleusercontent\.com$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Parses a Google Cloud OAuth client JSON (`client_secret_*.json`) and reports the client type
    /// ("installed" = Desktop app, "web" = Web application) so the UI can warn about redirect URI requirements.
    /// </summary>
    public static bool TryParseGoogleCredentialsJson(
        string? jsonContent,
        out GoogleOAuthCredentials credentials,
        out string? errorMessage)
    {
        credentials = GoogleOAuthCredentials.Empty;
        errorMessage = null;

        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            errorMessage = "The selected file is empty.";
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(jsonContent);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                errorMessage = "The selected file is not a Google OAuth client JSON object.";
                return false;
            }

            GoogleOAuthClientKind kind;
            JsonElement section;
            if (root.TryGetProperty("installed", out var installed) && installed.ValueKind == JsonValueKind.Object)
            {
                kind = GoogleOAuthClientKind.Desktop;
                section = installed;
            }
            else if (root.TryGetProperty("web", out var web) && web.ValueKind == JsonValueKind.Object)
            {
                kind = GoogleOAuthClientKind.Web;
                section = web;
            }
            else if (root.TryGetProperty("type", out var typeProp) && string.Equals(typeProp.GetString(), "service_account", StringComparison.OrdinalIgnoreCase))
            {
                errorMessage = "This is a service-account key, not an OAuth client. In Google Cloud Console create an OAuth client ID of type 'Desktop app' and download its JSON.";
                return false;
            }
            else
            {
                errorMessage = "This JSON is not a Google OAuth client file (expected an \"installed\" or \"web\" section). Download it from Google Auth Platform > Clients.";
                return false;
            }

            string Read(string name) =>
                section.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? (p.GetString() ?? string.Empty).Trim() : string.Empty;

            var redirectUris = new List<string>();
            if (section.TryGetProperty("redirect_uris", out var ru) && ru.ValueKind == JsonValueKind.Array)
            {
                foreach (var u in ru.EnumerateArray())
                {
                    if (u.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(u.GetString()))
                    {
                        redirectUris.Add(u.GetString()!.Trim());
                    }
                }
            }

            credentials = new GoogleOAuthCredentials(
                ClientId: Read("client_id"),
                ClientSecret: Read("client_secret"),
                Kind: kind,
                ProjectId: Read("project_id"),
                RedirectUris: redirectUris);

            if (string.IsNullOrWhiteSpace(credentials.ClientId))
            {
                errorMessage = "The JSON file does not contain a client_id.";
                return false;
            }

            if (string.IsNullOrWhiteSpace(credentials.ClientSecret) || credentials.ClientSecret.Contains('*'))
            {
                errorMessage = "The JSON file does not contain a usable client_secret. Download the JSON again from the client's page in Google Cloud Console (add a new secret if the old one is hidden).";
                return false;
            }

            return true;
        }
        catch (JsonException ex)
        {
            errorMessage = $"The selected file is not valid JSON: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// Offline format validation. Catches the common mistake of pasting the Client ID into the Client Secret field.
    /// </summary>
    public static GoogleCredentialFormatCheck ValidateGoogleCredentialFormat(string? clientId, string? clientSecret)
    {
        var problems = new List<string>();
        var warnings = new List<string>();
        var id = clientId?.Trim() ?? string.Empty;
        var secret = clientSecret?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(id))
        {
            problems.Add("Client ID is missing.");
        }
        else if (!GoogleClientIdRegex.IsMatch(id))
        {
            problems.Add("Client ID is not a Google OAuth client ID (expected '<number>-<id>.apps.googleusercontent.com').");
        }

        if (string.IsNullOrEmpty(secret))
        {
            problems.Add("Client Secret is missing.");
        }
        else if (string.Equals(secret, id, StringComparison.OrdinalIgnoreCase) ||
                 secret.EndsWith(".apps.googleusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            problems.Add("The Client Secret field contains a Client ID. The secret is a different value (normally starting with 'GOCSPX-').");
        }
        else if (secret.Any(char.IsWhiteSpace))
        {
            problems.Add("Client Secret contains spaces or line breaks.");
        }
        else if (secret.Length < 15)
        {
            problems.Add("Client Secret is too short to be a Google OAuth client secret.");
        }
        else if (!secret.StartsWith("GOCSPX-", StringComparison.Ordinal))
        {
            warnings.Add("Client Secret does not start with 'GOCSPX-'. Older Google secrets use a different format, so this may still be valid.");
        }

        return new GoogleCredentialFormatCheck(problems.Count == 0, problems, warnings);
    }

    public static string? ExtractGoogleProjectNumber(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return null;
        var m = GoogleClientIdRegex.Match(clientId.Trim());
        return m.Success ? m.Groups["project"].Value : null;
    }

    /// <summary>Client IDs are not secret, but shortening them keeps the UI readable.</summary>
    public static string MaskClientId(string? clientId)
    {
        if (string.IsNullOrWhiteSpace(clientId)) return "(none)";
        var id = clientId.Trim();
        const string suffix = ".apps.googleusercontent.com";
        var core = id.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? id[..^suffix.Length] : id;
        if (core.Length <= 22) return id;
        return $"{core[..17]}…{core[^4..]}{(id.Length != core.Length ? suffix : string.Empty)}";
    }

    /// <summary>
    /// Interprets Google's token endpoint response to a deliberately invalid authorization code.
    /// Valid client credentials produce `invalid_grant` (the fake code is rejected); bad credentials produce `invalid_client`.
    /// This verifies the Client ID / Secret pair without performing a sign-in.
    /// </summary>
    public static GoogleCredentialProbeResult InterpretTokenEndpointProbe(int httpStatusCode, string? responseBody)
    {
        string error = string.Empty;
        string description = string.Empty;
        try
        {
            if (!string.IsNullOrWhiteSpace(responseBody))
            {
                using var doc = JsonDocument.Parse(responseBody);
                if (doc.RootElement.TryGetProperty("error", out var e)) error = e.GetString() ?? string.Empty;
                if (doc.RootElement.TryGetProperty("error_description", out var d)) description = d.GetString() ?? string.Empty;
            }
        }
        catch (JsonException)
        {
            return new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.Unknown, $"Unexpected response from Google (HTTP {httpStatusCode}).");
        }

        var lowerDesc = description.ToLowerInvariant();
        return error switch
        {
            "invalid_grant" => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.Valid,
                "Google accepted this Client ID and Client Secret."),
            "invalid_client" when lowerDesc.Contains("secret") => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.SecretInvalid,
                "Google rejected the Client Secret for this Client ID (invalid_client)."),
            "invalid_client" when lowerDesc.Contains("not found") => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.ClientNotFound,
                "Google could not find this OAuth Client ID (invalid_client). It may be mistyped or deleted."),
            "invalid_client" => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.SecretInvalid,
                $"Google rejected the client credentials (invalid_client){(string.IsNullOrWhiteSpace(description) ? "." : $": {description}")}"),
            "deleted_client" => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.ClientNotFound,
                "This OAuth client was deleted in Google Cloud Console (deleted_client)."),
            "unauthorized_client" => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.Unknown,
                "Google says this client is not allowed to use this sign-in flow (unauthorized_client). Use a 'Desktop app' client."),
            _ => new GoogleCredentialProbeResult(GoogleCredentialProbeOutcome.Unknown,
                $"Google returned '{(string.IsNullOrWhiteSpace(error) ? $"HTTP {httpStatusCode}" : error)}' while validating credentials.")
        };
    }

    /// <summary>
    /// Adds `prompt=select_account consent` to a Google authorization URL so Google always shows the account picker
    /// (required to connect several Gmail accounts) and always returns a refresh token.
    /// </summary>
    public static string EnsureGoogleAccountSelectionPrompt(string authUrl)
    {
        if (string.IsNullOrWhiteSpace(authUrl) ||
            !Uri.TryCreate(authUrl, UriKind.Absolute, out var uri) ||
            !uri.Host.EndsWith("accounts.google.com", StringComparison.OrdinalIgnoreCase))
        {
            return authUrl;
        }

        var query = uri.Query.TrimStart('?');
        var parts = query.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => !p.StartsWith("prompt=", StringComparison.OrdinalIgnoreCase))
            .ToList();
        parts.Add("prompt=select_account%20consent");
        if (!parts.Any(p => p.StartsWith("access_type=", StringComparison.OrdinalIgnoreCase)))
        {
            parts.Add("access_type=offline");
        }

        var builder = new UriBuilder(uri) { Query = string.Join("&", parts) };
        return builder.Uri.AbsoluteUri;
    }

    public static string? TryExtractClientIdFromAuthUrl(string? authUrl)
    {
        if (string.IsNullOrWhiteSpace(authUrl) || !Uri.TryCreate(authUrl, UriKind.Absolute, out var uri)) return null;
        foreach (var part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx > 0 && string.Equals(part[..idx], "client_id", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(part[(idx + 1)..]);
            }
        }
        return null;
    }

    /// <summary>
    /// Removes client_id / client_secret from an `rclone authorize` base64 config blob so the secret is not visible on the
    /// long-running authorize process command line. The removed values are passed to rclone via environment variables instead.
    /// </summary>
    public static string StripClientCredentialsFromAuthorizeBlob(string blob, out string? clientId, out string? clientSecret)
    {
        clientId = null;
        clientSecret = null;
        if (string.IsNullOrWhiteSpace(blob)) return blob;

        try
        {
            var padded = blob.Trim().Replace('-', '+').Replace('_', '/');
            padded += (padded.Length % 4) switch { 2 => "==", 3 => "=", _ => string.Empty };
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(padded));

            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return blob;

            var kept = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                var value = prop.Value.ValueKind == JsonValueKind.String ? prop.Value.GetString() ?? string.Empty : prop.Value.GetRawText();
                if (prop.NameEquals("client_id")) { clientId = value; continue; }
                if (prop.NameEquals("client_secret")) { clientSecret = value; continue; }
                kept[prop.Name] = value;
            }

            if (clientId is null && clientSecret is null) return blob;

            var reencoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(kept))).TrimEnd('=');
            return reencoded;
        }
        catch
        {
            clientId = null;
            clientSecret = null;
            return blob;
        }
    }

    /// <summary>
    /// Errors that Google shows only on its own web page. They are not returned to LocalDrive, so the app can only offer
    /// guidance for them; it must never claim to have detected them.
    /// </summary>
    public static IReadOnlyList<OAuthBrowserErrorGuide> GoogleBrowserErrorGuides { get; } = new[]
    {
        new OAuthBrowserErrorGuide(
            "403 org_internal",
            "\"<App> can only be used within its organisation\"",
            "The OAuth app's Audience is Internal (Workspace-only).",
            "Configure OAuth Audience > Make external (Testing), then add each Gmail under Test users. Needs project owner rights; a Workspace admin policy may block it - otherwise create the client in a project with no organization."),
        new OAuthBrowserErrorGuide(
            "403 access_denied",
            "\"<App> has not completed the Google verification process\"",
            "The app is External/Testing and this Gmail address is not a test user.",
            "Configure OAuth Audience > Test users > Add users, add the exact Gmail address, Save, then retry."),
        new OAuthBrowserErrorGuide(
            "403 rate_limit_exceeded",
            "\"This app has reached its sign-in rate limit\"",
            "Google is throttling new sign-ins for this OAuth client (common for rclone's shared client).",
            "Use your own Desktop OAuth client (Import Credentials JSON) or wait and retry later."),
        new OAuthBrowserErrorGuide(
            "400 redirect_uri_mismatch",
            "\"The redirect URI in the request ... does not match\"",
            "The client is a Web application without http://127.0.0.1:53682/ registered.",
            "Create Desktop OAuth Client and import its JSON, or add http://127.0.0.1:53682/ to the Web client's redirect URIs."),
        new OAuthBrowserErrorGuide(
            "401 invalid_client",
            "\"The OAuth client was not found\"",
            "The Client ID is wrong or the client was deleted.",
            "Re-import the credentials JSON and click Validate Credentials."),
        new OAuthBrowserErrorGuide(
            "invalid_grant",
            "\"Token has been expired or revoked\"",
            "The saved authorization expired or was revoked (Testing-mode refresh tokens expire after 7 days).",
            "Reauthenticate the account in My Cloud Drives; publish the app to In production to stop weekly expiry.")
    };
}

public enum GoogleOAuthClientKind
{
    Unknown,
    Desktop,
    Web
}

public sealed record GoogleOAuthCredentials(
    string ClientId,
    string ClientSecret,
    GoogleOAuthClientKind Kind,
    string ProjectId,
    IReadOnlyList<string> RedirectUris)
{
    public static GoogleOAuthCredentials Empty { get; } = new(string.Empty, string.Empty, GoogleOAuthClientKind.Unknown, string.Empty, Array.Empty<string>());

    /// <summary>Desktop clients accept any loopback port; Web clients must list the exact rclone callback.</summary>
    public bool SupportsRcloneLoopbackRedirect =>
        Kind == GoogleOAuthClientKind.Desktop ||
        RedirectUris.Any(u => u.TrimEnd('/').Equals(OAuthHelper.DefaultRcloneRedirectUri.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
}

public sealed record GoogleCredentialFormatCheck(
    bool IsValid,
    IReadOnlyList<string> Problems,
    IReadOnlyList<string> Warnings);

public enum GoogleCredentialProbeOutcome
{
    Valid,
    SecretInvalid,
    ClientNotFound,
    NetworkError,
    Unknown
}

public sealed record GoogleCredentialProbeResult(GoogleCredentialProbeOutcome Outcome, string Message)
{
    public bool IsValid => Outcome == GoogleCredentialProbeOutcome.Valid;
}

public sealed record OAuthBrowserErrorGuide(string Code, string BrowserMessage, string Meaning, string Fix);
