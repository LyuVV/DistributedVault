namespace DistributedVault.Core;

/// <summary>
/// Resolves a current access token for a provider. Implementations may refresh OAuth tokens
/// transparently; callers should invalidate a token after an authentication failure.
/// </summary>
public interface ITokenProvider
{
    ValueTask<string?> GetAccessTokenAsync(string providerId, CancellationToken ct = default);

    ValueTask InvalidateAsync(string providerId, CancellationToken ct = default);
}
