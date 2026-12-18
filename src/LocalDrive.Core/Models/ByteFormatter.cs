namespace LocalDrive.Core.Models;

public static class ByteFormatter
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string FormatBytes(long? bytes, string unavailableText = "Unavailable")
    {
        if (bytes is null || bytes.Value < 0)
        {
            return unavailableText;
        }

        if (bytes.Value == 0)
        {
            return "0 B";
        }

        double val = bytes.Value;
        int unitIdx = 0;
        while (val >= 1024.0 && unitIdx < Units.Length - 1)
        {
            val /= 1024.0;
            unitIdx++;
        }

        return unitIdx == 0
            ? $"{bytes.Value} B"
            : $"{val:0.##} {Units[unitIdx]}";
    }

    public static string FormatSpeed(double bytesPerSecond)
    {
        if (bytesPerSecond <= 0.5)
        {
            return "0 B/s";
        }

        double val = bytesPerSecond;
        int unitIdx = 0;
        while (val >= 1024.0 && unitIdx < Units.Length - 1)
        {
            val /= 1024.0;
            unitIdx++;
        }

        return $"{val:0.##} {Units[unitIdx]}/s";
    }

    public static string FormatEta(long? seconds)
    {
        if (seconds is null || seconds.Value < 0)
        {
            return "—";
        }

        var ts = TimeSpan.FromSeconds(seconds.Value);
        if (ts.TotalHours >= 1)
        {
            return $"{(int)ts.TotalHours}h {ts.Minutes:D2}m {ts.Seconds:D2}s";
        }
        if (ts.TotalMinutes >= 1)
        {
            return $"{ts.Minutes}m {ts.Seconds:D2}s";
        }
        return $"{ts.Seconds}s";
    }

    public static string ToRcloneSizeArgument(long bytes)
    {
        const long gb = 1024L * 1024L * 1024L;
        const long mb = 1024L * 1024L;
        if (bytes >= gb && bytes % gb == 0)
        {
            return $"{bytes / gb}G";
        }
        if (bytes >= mb)
        {
            return $"{Math.Max(1, bytes / mb)}M";
        }
        return $"{Math.Max(1024, bytes)}B";
    }
}
