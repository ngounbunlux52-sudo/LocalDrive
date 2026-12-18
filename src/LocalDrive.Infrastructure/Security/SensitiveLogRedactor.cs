using System.Text.RegularExpressions;

namespace LocalDrive.Infrastructure.Security;

/// <summary>
/// Redacts OAuth tokens, refresh tokens, client secrets, RC credentials, and passwords
/// from log entries and diagnostic strings so secrets never appear in plaintext logs.
/// </summary>
public static partial class SensitiveLogRedactor
{
    private static readonly Regex[] Patterns =
    {
        new(@"(?i)(""access_token""\s*:\s*"")[^""]+("")", RegexOptions.Compiled),
        new(@"(?i)(""refresh_token""\s*:\s*"")[^""]+("")", RegexOptions.Compiled),
        new(@"(?i)(""client_secret""\s*:\s*"")[^""]+("")", RegexOptions.Compiled),
        new(@"(?i)(""id_token""\s*:\s*"")[^""]+("")", RegexOptions.Compiled),
        new(@"(?i)(""password""\s*:\s*"")[^""]+("")", RegexOptions.Compiled),
        new(@"(?i)(Authorization\s*:\s*(?:Bearer|Basic)\s+)\S+", RegexOptions.Compiled),
        new(@"(?i)(--rc-pass(?:=|\s+))\S+", RegexOptions.Compiled),
        new(@"(?i)(client_secret\s*=\s*)\S+", RegexOptions.Compiled),
        new(@"(?i)(secret_access_key\s*[:=]\s*)\S+", RegexOptions.Compiled),
        new(@"(?i)(token\s*=\s*)\{[^\r\n]+\}", RegexOptions.Compiled),
        new(@"(?i)(RCLONE_CONFIG_PASS\s*=\s*)\S+", RegexOptions.Compiled),
        new(@"(?i)(LD_BOOTSTRAP_PASS\s*=\s*)\S+", RegexOptions.Compiled),
        new(@"(?i)([?&](?:code|access_token|refresh_token|client_secret)=)[^&\s""'<>]+", RegexOptions.Compiled),
        new(@"(?i)(pass(?:word)?\s*=\s*)\S+", RegexOptions.Compiled),
        new(@"GOCSPX-[A-Za-z0-9_\-]+", RegexOptions.Compiled)
    };

    public static string Redact(string? input)
    {
        if (string.IsNullOrEmpty(input))
        {
            return string.Empty;
        }

        var current = input;
        foreach (var regex in Patterns)
        {
            current = regex.Replace(current, match =>
                match.Groups.Count >= 3
                    ? $"{match.Groups[1].Value}[REDACTED]{match.Groups[2].Value}"
                    : match.Groups.Count == 2
                        ? $"{match.Groups[1].Value}[REDACTED]"
                        : "[REDACTED]");
        }

        return current;
    }
}
