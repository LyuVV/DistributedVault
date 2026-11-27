namespace DistributedVault.Core;

public sealed record VaultIssue(
    DateTimeOffset At,
    string Code,
    string Message,
    string? ObjectKey = null);

public sealed record VaultStatus(
    string Watermark,
    int EntryCount,
    int PendingWrites,
    int HealthyProviders,
    IReadOnlyList<VaultIssue> RecentIssues);
