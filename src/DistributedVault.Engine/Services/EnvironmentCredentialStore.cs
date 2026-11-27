using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

internal sealed class EnvironmentCredentialStore : ICredentialStore
{
    public ValueTask<string?> GetAsync(string name, CancellationToken ct = default) =>
        ValueTask.FromResult(Environment.GetEnvironmentVariable(name));
}
