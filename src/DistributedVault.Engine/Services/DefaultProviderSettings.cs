using System.Text;
using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal sealed class DefaultProviderSettings : IProviderSettings
{
    private readonly IReadOnlyDictionary<string, ProviderDefinition> _definitions;
    private readonly ICredentialStore _credentials;

    public DefaultProviderSettings(IOptions<VaultOptions> options, ICredentialStore credentials)
    {
        _credentials = credentials;
        _definitions = options.Value.Providers
            .Where(p => !string.IsNullOrWhiteSpace(p.Id))
            .GroupBy(p => p.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
    }

    public string GetRoot(string providerId) =>
        _definitions.TryGetValue(providerId, out var definition) ? definition.Root : string.Empty;

    public string? GetToken(string providerId) =>
        _credentials.GetAsync(EnvironmentVariableName(providerId)).AsTask().GetAwaiter().GetResult();

    public string? GetSetting(string providerId, string name) =>
        _definitions.TryGetValue(providerId, out var definition) &&
        definition.Settings.TryGetValue(name, out var value)
            ? value
            : null;

    internal static string EnvironmentVariableName(string providerId)
    {
        var builder = new StringBuilder("DV_PROVIDER_");
        foreach (var c in providerId)
            builder.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_');
        return builder.ToString() + "_TOKEN";
    }
}
