using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

/// <summary>
/// Effective chunk size is the smallest MaxChunkSize among the configured providers,
/// so every replica can store every chunk.
/// </summary>
internal sealed class ChunkSizePolicy
{
    public const string SettingName = "MaxChunkSize";
    private const long Minimum = 64L * 1024;
    private const long Maximum = 64L * 1024 * 1024;

    private readonly ProviderRegistry _registry;
    private readonly VaultOptions _options;

    public ChunkSizePolicy(ProviderRegistry registry, IOptions<VaultOptions> options)
    {
        _registry = registry;
        _options = options.Value;
    }

    public long GetChunkSize()
    {
        var defaults = _options.DefaultChunkSize > 0 ? _options.DefaultChunkSize : Maximum;

        var candidates = _registry.All.Select(provider =>
        {
            var definition = _options.Providers
                .FirstOrDefault(p => string.Equals(p.Id, provider.Id, StringComparison.OrdinalIgnoreCase));

            var configured = defaults;
            if (definition is not null &&
                definition.Settings.TryGetValue(SettingName, out var raw) &&
                long.TryParse(raw, out var parsed) && parsed > 0)
                configured = parsed;

            return Math.Min(configured, provider.Capabilities.MaxObjectSize);
        }).ToArray();

        var result = candidates.Length == 0 ? defaults : candidates.Min();
        return Math.Clamp(result, Minimum, Maximum);
    }
}
