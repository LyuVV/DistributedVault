using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal sealed class ObjectKeyFactory
{
    private readonly string _vaultId;

    public ObjectKeyFactory(IOptions<VaultOptions> options)
    {
        _vaultId = options.Value.VaultId;
    }

    public ObjectPrefix DataPrefix => ObjectPrefix.From($"v1/{_vaultId}/data/");

    public ObjectPrefix CommitPrefix => ObjectPrefix.From($"v1/{_vaultId}/commits/");

    public ObjectKey Data(string hash) => ObjectKey.From($"v1/{_vaultId}/data/{hash}");

    public ObjectKey Commit(string commitId) => ObjectKey.From($"v1/{_vaultId}/commits/{commitId}");

    public static string CommitIdFromKey(ObjectKey key)
    {
        var value = key.Value;
        var index = value.LastIndexOf('/');
        return index < 0 ? value : value[(index + 1)..];
    }
}
