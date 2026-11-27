using System.Collections.Concurrent;
using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

internal sealed class ProviderRegistry
{
    private readonly ConcurrentDictionary<string, IStorageProvider> _providers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ProviderHealthTracker _health;

    public ProviderRegistry(IEnumerable<IStorageProvider> providers, ProviderHealthTracker health)
    {
        _health = health;
        foreach (var provider in providers)
            _providers[provider.Id] = provider;
    }

    public IReadOnlyCollection<IStorageProvider> All => _providers.Values.ToArray();

    public IReadOnlyCollection<IStorageProvider> Healthy =>
        _providers.Values.Where(p => _health.IsHealthy(p.Id)).ToArray();

    public bool TryGet(string id, out IStorageProvider provider) => _providers.TryGetValue(id, out provider!);

    public void Report(string id, bool success) => _health.Report(id, success);
}
