namespace LocalDrive.Core.Validation;

public sealed record FilenameValidationResult(
    bool IsValid,
    string? ErrorMessage,
    string SanitizedSuggestion);

public static class WindowsFilenameValidator
{
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly char[] InvalidChars = { '<', '>', ':', '"', '/', '\\', '|', '?', '*' };

    public static FilenameValidationResult Validate(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return new FilenameValidationResult(false, "File or folder name cannot be empty.", "Untitled");
        }

        if (name is "." or "..")
        {
            return new FilenameValidationResult(false, "Relative navigation names '.' and '..' are not valid filenames.", "Untitled");
        }

        foreach (var ch in name)
        {
            if (char.IsControl(ch) || InvalidChars.Contains(ch))
            {
                return new FilenameValidationResult(
                    false,
                    $"Name contains character '{(char.IsControl(ch) ? $"0x{(int)ch:X2}" : ch.ToString())}' which is forbidden on Windows filesystems.",
                    Sanitize(name));
            }
        }

        if (name.EndsWith(' ') || name.EndsWith('.'))
        {
            return new FilenameValidationResult(
                false,
                "Windows filenames cannot end with a trailing space or period.",
                Sanitize(name));
        }

        var baseName = Path.GetFileNameWithoutExtension(name);
        var checkName = string.IsNullOrEmpty(baseName) ? name : baseName;
        if (ReservedDeviceNames.Contains(checkName))
        {
            return new FilenameValidationResult(
                false,
                $"'{checkName}' is a reserved Windows device name and cannot be accessed normally in Windows File Explorer.",
                Sanitize(name));
        }

        if (name.Length > 255)
        {
            return new FilenameValidationResult(
                false,
                "Windows individual filename components cannot exceed 255 characters.",
                Sanitize(name));
        }

        return new FilenameValidationResult(true, null, name);
    }

    public static string Sanitize(string? rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName))
        {
            return "Untitled";
        }

        var chars = rawName
            .Select(ch => (char.IsControl(ch) || InvalidChars.Contains(ch)) ? '_' : ch)
            .ToArray();
        var cleaned = new string(chars).Trim(' ', '.');
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = "Untitled";
        }

        var baseName = Path.GetFileNameWithoutExtension(cleaned);
        var ext = Path.GetExtension(cleaned);
        var checkName = string.IsNullOrEmpty(baseName) ? cleaned : baseName;
        if (ReservedDeviceNames.Contains(checkName))
        {
            cleaned = $"_{checkName}{ext}";
        }

        return cleaned.Length > 255 ? cleaned[..255].TrimEnd(' ', '.') : cleaned;
    }
}
