using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

internal sealed class ReplicationExecutor
{
    private readonly ProviderRegistry _registry;

    public ReplicationExecutor(ProviderRegistry registry) => _registry = registry;

    public async Task ExecuteAsync(PendingWrite item, CancellationToken ct = default)
    {
        if (!_registry.TryGet(item.ProviderId, out var provider))
            throw new InvalidOperationException($"Provider '{item.ProviderId}' is not registered.");

        await using var stream = new FileStream(item.SourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await provider.PutAsync(ObjectKey.From(item.Key), stream, ct);
        _registry.Report(provider.Id, true);
    }
}
