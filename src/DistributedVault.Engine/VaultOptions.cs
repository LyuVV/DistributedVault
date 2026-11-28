namespace DistributedVault.Engine;

public enum WritePolicy
{
    /// <summary>Return after the intent is durably stored locally; replicate in the background.</summary>
    Async = 0,
    /// <summary>Wait for an acknowledgement from every selected replica.</summary>
    All = 1,
    /// <summary>Wait for a majority of the selected replicas.</summary>
    Quorum = 2
}

public sealed class ProviderDefinition
{
    public string Id { get; set; } = string.Empty;
    public string Root { get; set; } = string.Empty;

    /// <summary>Provider-specific settings, for example Owner/Repo/Branch for GitHub.</summary>
    public Dictionary<string, string> Settings { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed class VaultOptions
{
    public string VaultId { get; set; } = "default";

    public string NodeId { get; set; } = string.Empty;

    public string StatePath { get; set; } = Path.Combine(".vault", "state.json");

    public string PendingWritesPath { get; set; } = Path.Combine(".vault", "pending.json");

    public string StagingPath { get; set; } = Path.Combine(".vault", "staging");

    /// <summary>Fallback chunk size in bytes when a provider does not define MaxChunkSize.</summary>
    public long DefaultChunkSize { get; set; } = 8L * 1024 * 1024;

    public int Copies { get; set; } = 3;

    public bool DistinctProviders { get; set; } = true;

    public WritePolicy WritePolicy { get; set; } = WritePolicy.Async;

    public TimeSpan SyncInterval { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan RepairInterval { get; set; } = TimeSpan.FromMinutes(5);

    public TimeSpan OrphanRetention { get; set; } = TimeSpan.FromDays(7);

    public TimeSpan RetryBackoff { get; set; } = TimeSpan.FromSeconds(2);

    public int MaxRetryAttempts { get; set; } = 20;

    public int MaxConcurrentReplications { get; set; } = 8;

    public List<ProviderDefinition> Providers { get; set; } = [];
}
