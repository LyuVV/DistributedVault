namespace DistributedVault.Engine;

public sealed class OAuthProviderOptions
{
    /// <summary>OAuth 2.0 token endpoint. Defaults are built in for gdrive and yandex.</summary>
    public string TokenEndpoint { get; set; } = string.Empty;
}

public sealed class RefreshTokenOptions
{
    public Dictionary<string, OAuthProviderOptions> Providers { get; set; } =
        new(StringComparer.OrdinalIgnoreCase);
}
