namespace DistributedVault.Core;

public sealed record ProviderCapabilities(
    long MaxObjectSize = long.MaxValue,
    bool SupportsPrefixListing = true);
