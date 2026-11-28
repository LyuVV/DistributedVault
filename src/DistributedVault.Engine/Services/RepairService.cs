using System.Security.Cryptography;
using DistributedVault.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal sealed class RepairService
{
    private readonly VaultState _state;
    private readonly ProviderRegistry _registry;
    private readonly ObjectKeyFactory _keys;
    private readonly ReplicationPlanner _planner;
    private readonly RaceReader _reader;
    private readonly IVaultDiagnostics _diagnostics;
    private readonly ITimeProvider _time;
    private readonly TimeSpan _retention;
    private readonly ILogger<RepairService> _logger;

    public RepairService(
        VaultState state,
        ProviderRegistry registry,
        ObjectKeyFactory keys,
        ReplicationPlanner planner,
        RaceReader reader,
        IVaultDiagnostics diagnostics,
        ITimeProvider time,
        IOptions<VaultOptions> options,
        ILogger<RepairService> logger)
    {
        _state = state;
        _registry = registry;
        _keys = keys;
        _planner = planner;
        _reader = reader;
        _diagnostics = diagnostics;
        _time = time;
        _retention = options.Value.OrphanRetention;
        _logger = logger;
    }

    public async Task RepairAsync(CancellationToken ct = default)
    {
        var dataKeys = _state.Entries.Values
            .Where(e => !e.IsDeleted && !e.IsDirectory)
            .SelectMany(e => e.Chunks is { Count: > 0 }
                ? e.Chunks.Select(c => _keys.Data(c.Hash))
                : [_keys.Data(e.ContainerHash)])
            .DistinctBy(k => k.Value)
            .ToArray();
        var commitKeys = _state.KnownCommits.Select(_keys.Commit).DistinctBy(k => k.Value).ToArray();
        var desired = dataKeys.Concat(commitKeys).ToDictionary(k => k.Value, k => k);

        foreach (var key in desired.Values)
        {
            ct.ThrowIfCancellationRequested();
            var targets = _planner.Select(key);
            foreach (var target in targets)
            {
                if (!_registry.TryGet(target, out var provider))
                    continue;

                bool exists;
                try
                {
                    exists = await provider.ExistsAsync(key, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _registry.Report(provider.Id, false);
                    _diagnostics.ReportIssue(new VaultIssue(
                        _time.UtcNow, "ProviderCheckFailed", $"Cannot check {key.Value} on {provider.Id}: {ex.Message}", key.Value));
                    continue;
                }

                if (exists)
                    continue;

                var source = await _reader.ReadFirstAsync(key, _registry.Healthy, ct: ct);
                if (source is null)
                {
                    _diagnostics.ReportIssue(new VaultIssue(
                        _time.UtcNow, "DataLoss", $"No healthy replica of {key.Value} exists.", key.Value));
                    continue;
                }

                if (dataKeys.Any(k => k.Value == key.Value))
                {
                    var expectedHash = key.Value[(key.Value.LastIndexOf('/') + 1)..];
                    var actualHash = Convert.ToHexString(SHA256.HashData(source));
                    if (!string.Equals(expectedHash, actualHash, StringComparison.OrdinalIgnoreCase))
                    {
                        _diagnostics.ReportIssue(new VaultIssue(
                            _time.UtcNow, "IntegrityFailure", $"Source replica of {key.Value} is corrupt.", key.Value));
                        continue;
                    }
                }

                try
                {
                    using var stream = new MemoryStream(source);
                    await provider.PutAsync(key, stream, ct);
                    _registry.Report(provider.Id, true);
                    _logger.LogInformation("Restored {Key} on {Provider}.", key.Value, provider.Id);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _registry.Report(provider.Id, false);
                    _diagnostics.ReportIssue(new VaultIssue(
                        _time.UtcNow, "RepairFailed", $"Cannot restore {key.Value} on {provider.Id}: {ex.Message}", key.Value));
                }
            }
        }

        await CollectGarbageAsync(dataKeys, commitKeys, ct);
    }

    private async Task CollectGarbageAsync(
        IReadOnlyCollection<ObjectKey> dataKeys,
        IReadOnlyCollection<ObjectKey> commitKeys,
        CancellationToken ct)
    {
        var cutoff = _time.UtcNow - _retention;
        foreach (var provider in _registry.All)
        {
            foreach (var (prefix, desired) in new[]
                     {
                         (_keys.DataPrefix, dataKeys),
                         (_keys.CommitPrefix, commitKeys)
                     })
            {
                var stale = new List<ObjectKey>();
                try
                {
                    await foreach (var info in provider.ListAsync(prefix, ct))
                    {
                        if (desired.Any(k => k.Value == info.Key.Value))
                            continue;
                        // Unknown age (e.g. GitHub Contents API) means "keep" — never guess.
                        if (info.LastModified is not { } modified)
                            continue;
                        if (modified > cutoff)
                            continue;
                        stale.Add(info.Key);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _diagnostics.ReportIssue(new VaultIssue(
                        _time.UtcNow, "GcListFailed", $"Cannot list {prefix} on {provider.Id}: {ex.Message}"));
                    continue;
                }

                foreach (var key in stale)
                {
                    try
                    {
                        await provider.DeleteAsync(key, ct);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _diagnostics.ReportIssue(new VaultIssue(
                            _time.UtcNow, "GcDeleteFailed", $"Cannot delete {key.Value} on {provider.Id}: {ex.Message}", key.Value));
                    }
                }
            }
        }
    }
}
