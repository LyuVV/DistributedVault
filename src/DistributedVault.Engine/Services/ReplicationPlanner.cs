using System.Security.Cryptography;
using System.Text;
using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

/// <summary>
/// Deterministic replica selection: every node computes the same ordered provider list for a key.
/// </summary>
internal sealed class ReplicationPlanner
{
    private readonly ProviderRegistry _registry;
    private readonly byte[] _vaultId;
    private readonly int _copies;
    private readonly bool _distinctProviders;

    public ReplicationPlanner(ProviderRegistry registry, IOptions<VaultOptions> options)
    {
        _registry = registry;
        _vaultId = Encoding.UTF8.GetBytes(options.Value.VaultId);
        _copies = Math.Max(1, options.Value.Copies);
        _distinctProviders = options.Value.DistinctProviders;
    }

    public IReadOnlyList<string> Select(ObjectKey key)
    {
        var candidates = _registry.Healthy
            .Where(p => p.Capabilities.SupportsPrefixListing)
            .Select(p => p.Id)
            .ToArray();

        if (!_distinctProviders)
            return candidates.Take(_copies).ToArray();

        return candidates
            .OrderBy(id => HMACSHA256.HashData(_vaultId, Encoding.UTF8.GetBytes(id + "|" + key.Value)),
                Comparer<byte[]>.Create(static (a, b) => a.AsSpan().SequenceCompareTo(b)))
            .Take(_copies)
            .ToArray();
    }
}
