namespace LocalDrive.Core.Models;

public sealed record StorageQuotaInfo
{
    public bool IsAvailable { get; init; }
    public long? TotalBytes { get; init; }
    public long? UsedBytes { get; init; }
    public long? FreeBytes { get; init; }
    public long? TrashedBytes { get; init; }
    public long? OtherBytes { get; init; }
    public string QuotaDeduplicationKey { get; init; } = string.Empty;
    public DateTimeOffset RetrievedUtc { get; init; } = DateTimeOffset.UtcNow;

    public string TotalFormatted => IsAvailable ? ByteFormatter.FormatBytes(TotalBytes) : "Unavailable";
    public string UsedFormatted => IsAvailable ? ByteFormatter.FormatBytes(UsedBytes) : "Unavailable";
    public string FreeFormatted => IsAvailable ? ByteFormatter.FormatBytes(FreeBytes) : "Unavailable";
    public double UsagePercent => (IsAvailable && TotalBytes is > 0 && UsedBytes is >= 0)
        ? Math.Clamp((double)UsedBytes.Value / TotalBytes.Value * 100.0, 0.0, 100.0)
        : 0.0;

    public static StorageQuotaInfo Unavailable(string dedupKey = "") => new()
    {
        IsAvailable = false,
        QuotaDeduplicationKey = dedupKey,
        RetrievedUtc = DateTimeOffset.UtcNow
    };
}

public sealed record AggregatedQuotaSummary(
    int TotalAccounts,
    int AccountsReportingQuota,
    int DeduplicatedSharedAccounts,
    bool HasAnyQuotaData,
    long TotalBytes,
    long UsedBytes,
    long RemainingBytes)
{
    public string TotalFormatted => HasAnyQuotaData ? ByteFormatter.FormatBytes(TotalBytes) : "Unavailable";
    public string UsedFormatted => HasAnyQuotaData ? ByteFormatter.FormatBytes(UsedBytes) : "Unavailable";
    public string RemainingFormatted => HasAnyQuotaData ? ByteFormatter.FormatBytes(RemainingBytes) : "Unavailable";
    public double UsagePercent => (HasAnyQuotaData && TotalBytes > 0)
        ? Math.Clamp((double)UsedBytes / TotalBytes * 100.0, 0.0, 100.0)
        : 0.0;

    public static AggregatedQuotaSummary Aggregate(IEnumerable<CloudAccount> accounts)
    {
        var list = accounts.ToList();
        var seenQuotaGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        long used = 0;
        long free = 0;
        int reporting = 0;
        int deduped = 0;

        foreach (var account in list)
        {
            var q = account.Quota;
            if (q is null || !q.IsAvailable)
            {
                continue;
            }

            reporting++;
            var groupKey = !string.IsNullOrWhiteSpace(q.QuotaDeduplicationKey)
                ? q.QuotaDeduplicationKey
                : !string.IsNullOrWhiteSpace(account.AccountEmailOrIdentity)
                    ? $"{account.RcloneBackendType}:{account.AccountEmailOrIdentity.Trim().ToLowerInvariant()}"
                    : $"unique:{account.Id}";

            if (!seenQuotaGroups.Add(groupKey))
            {
                // Avoid double-counting shared cloud storage quota across multiple folder mounts of the same account
                deduped++;
                continue;
            }

            if (q.TotalBytes is > 0)
            {
                total += q.TotalBytes.Value;
            }
            if (q.UsedBytes is >= 0)
            {
                used += q.UsedBytes.Value;
            }
            if (q.FreeBytes is >= 0)
            {
                free += q.FreeBytes.Value;
            }
            else if (q.TotalBytes is > 0 && q.UsedBytes is >= 0)
            {
                free += Math.Max(0, q.TotalBytes.Value - q.UsedBytes.Value);
            }
        }

        return new AggregatedQuotaSummary(
            TotalAccounts: list.Count,
            AccountsReportingQuota: reporting,
            DeduplicatedSharedAccounts: deduped,
            HasAnyQuotaData: reporting > 0 && (total > 0 || used > 0 || free > 0),
            TotalBytes: total,
            UsedBytes: used,
            RemainingBytes: free);
    }
}
