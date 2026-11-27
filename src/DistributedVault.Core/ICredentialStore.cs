namespace DistributedVault.Core;

public interface ICredentialStore
{
    ValueTask<string?> GetAsync(string name, CancellationToken ct = default);
}

public interface IProviderSettings
{
    string GetRoot(string providerId);

    string? GetToken(string providerId);

    /// <summary>Provider-specific settings such as repository owner, name or branch.</summary>
    string? GetSetting(string providerId, string name) => null;
}

public interface ITimeProvider
{
    DateTimeOffset UtcNow { get; }
}
