namespace LocalDrive.Core.Validation;

public sealed record DriveLetterValidationResult(
    bool IsValid,
    char NormalizedLetter,
    string? ErrorReason);

public static class DriveLetterValidator
{
    private static readonly HashSet<char> ReservedSystemLetters = new() { 'A', 'B', 'C' };

    public static DriveLetterValidationResult Validate(
        string? candidate,
        IEnumerable<char>? existingSystemDrives = null,
        IEnumerable<char>? configuredMountLetters = null)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return new DriveLetterValidationResult(false, '\0', "Drive letter cannot be empty.");
        }

        var trimmed = candidate.Trim().TrimEnd(':', '\\', '/');
        if (trimmed.Length != 1 || !char.IsAsciiLetter(trimmed[0]))
        {
            return new DriveLetterValidationResult(false, '\0', $"'{candidate}' is not a valid Windows drive letter (use D: through Z:).");
        }

        var upper = char.ToUpperInvariant(trimmed[0]);
        if (ReservedSystemLetters.Contains(upper))
        {
            return new DriveLetterValidationResult(false, upper, $"Drive letter {upper}: is reserved for Windows system or legacy hardware drives.");
        }

        var systemDrives = (existingSystemDrives ?? GetActiveWindowsDriveLetters())
            .Select(char.ToUpperInvariant)
            .ToHashSet();

        if (systemDrives.Contains(upper))
        {
            return new DriveLetterValidationResult(false, upper, $"Drive letter {upper}: is already in use by a physical disk, network share, or active virtual drive.");
        }

        if (configuredMountLetters is not null)
        {
            var configuredSet = configuredMountLetters.Select(char.ToUpperInvariant).ToHashSet();
            if (configuredSet.Contains(upper))
            {
                return new DriveLetterValidationResult(false, upper, $"Drive letter {upper}: is already assigned to another LocalDrive account.");
            }
        }

        return new DriveLetterValidationResult(true, upper, null);
    }

    public static IReadOnlyList<char> GetActiveWindowsDriveLetters()
    {
        var result = new HashSet<char>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            if (!string.IsNullOrEmpty(drive.Name) && char.IsAsciiLetter(drive.Name[0]))
            {
                result.Add(char.ToUpperInvariant(drive.Name[0]));
            }
        }
        return result.OrderBy(c => c).ToArray();
    }

    public static IReadOnlyList<char> GetAvailableDriveLetters(IEnumerable<char>? configuredLettersToExclude = null)
    {
        var active = GetActiveWindowsDriveLetters().ToHashSet();
        var excluded = (configuredLettersToExclude ?? Array.Empty<char>())
            .Select(char.ToUpperInvariant)
            .ToHashSet();

        var available = new List<char>();
        for (char c = 'G'; c <= 'Z'; c++)
        {
            if (!active.Contains(c) && !excluded.Contains(c))
            {
                available.Add(c);
            }
        }
        for (char c = 'D'; c <= 'F'; c++)
        {
            if (!active.Contains(c) && !excluded.Contains(c))
            {
                available.Add(c);
            }
        }
        return available;
    }

    public static string SanitizeVolumeName(string? desiredName, string fallback = "LocalDrive Cloud")
    {
        if (string.IsNullOrWhiteSpace(desiredName))
        {
            return fallback;
        }

        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars()) { ':', '/', '\\', '*', '?', '"', '<', '>', '|' };
        var cleaned = new string(desiredName.Trim().Where(ch => !invalid.Contains(ch) && !char.IsControl(ch)).ToArray()).Trim();
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return fallback;
        }

        // NTFS/FAT/WinFsp volume labels work best within 32 characters
        return cleaned.Length > 32 ? cleaned[..32].Trim() : cleaned;
    }
}
