namespace LocalDrive.Core.Validation;

public sealed record CachePathValidationResult(
    bool IsValid,
    string? NormalizedFullPath,
    string? ErrorMessage);

public static class CachePathValidator
{
    public static CachePathValidationResult Validate(
        string? candidatePath,
        IEnumerable<char>? virtualDriveLetters)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return new CachePathValidationResult(false, null, "Cache folder path cannot be empty.");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath.Trim());
        }
        catch (Exception ex)
        {
            return new CachePathValidationResult(false, null, $"Invalid directory path: {ex.Message}");
        }

        if (fullPath.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return new CachePathValidationResult(false, null, "Cache directory must reside on a local physical disk, not a UNC network share.");
        }

        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrWhiteSpace(root) || !char.IsAsciiLetter(root[0]))
        {
            return new CachePathValidationResult(false, null, "Cache directory must specify a valid local Windows physical disk drive letter.");
        }

        var rootLetter = char.ToUpperInvariant(root[0]);
        var virtualSet = (virtualDriveLetters ?? Array.Empty<char>())
            .Select(char.ToUpperInvariant)
            .ToHashSet();

        if (virtualSet.Contains(rootLetter))
        {
            return new CachePathValidationResult(
                false,
                null,
                $"Cache directory cannot be stored inside LocalDrive's own virtual cloud drive ({rootLetter}:). Select a physical SSD or HDD.");
        }

        try
        {
            var driveInfo = new DriveInfo(root);
            if (!driveInfo.IsReady)
            {
                return new CachePathValidationResult(false, null, $"Physical drive {rootLetter}: is not ready or accessible.");
            }

            if (driveInfo.DriveType == DriveType.Network || driveInfo.DriveType == DriveType.CDRom)
            {
                return new CachePathValidationResult(false, null, $"Drive {rootLetter}: is a {driveInfo.DriveType} volume. Please choose a local fixed or removable physical disk.");
            }

            // Detect WinFsp / Rclone filesystem format so cache is never placed on another Rclone mount
            if (string.Equals(driveInfo.DriveFormat, "rclone", StringComparison.OrdinalIgnoreCase) ||
                driveInfo.DriveFormat.Contains("FUSE", StringComparison.OrdinalIgnoreCase) ||
                driveInfo.DriveFormat.Contains("WinFsp", StringComparison.OrdinalIgnoreCase))
            {
                return new CachePathValidationResult(
                    false,
                    null,
                    $"Drive {rootLetter}: is a virtual FUSE/WinFsp filesystem ({driveInfo.DriveFormat}). Cache must be placed on a physical local disk.");
            }
        }
        catch (Exception ex)
        {
            return new CachePathValidationResult(false, null, $"Could not verify physical drive {rootLetter}: — {ex.Message}");
        }

        return new CachePathValidationResult(true, fullPath, null);
    }
}
