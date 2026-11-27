using System.Security.Cryptography;
using System.Text.Json;
using DistributedVault.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal sealed class SyncService
{
    private readonly ProviderRegistry _registry;
    private readonly ObjectKeyFactory _keys;
    private readonly RaceReader _reader;
    private readonly IEncryptionProvider _encryption;
    private readonly VaultState _state;
    private readonly LocalStateStore _stateStore;
    private readonly LamportClock _clock;
    private readonly IVaultDiagnostics _diagnostics;
    private readonly ITimeProvider _time;
    private readonly SemaphoreSlim _stateGate;
    private readonly string _nodeId;
    private readonly ILogger<SyncService> _logger;

    public SyncService(
        ProviderRegistry registry,
        ObjectKeyFactory keys,
        RaceReader reader,
        IEncryptionProvider encryption,
        VaultState state,
        LocalStateStore stateStore,
        LamportClock clock,
        IVaultDiagnostics diagnostics,
        ITimeProvider time,
        SemaphoreSlim stateGate,
        IOptions<VaultOptions> options,
        ILogger<SyncService> logger)
    {
        _registry = registry;
        _keys = keys;
        _reader = reader;
        _encryption = encryption;
        _state = state;
        _stateStore = stateStore;
        _clock = clock;
        _diagnostics = diagnostics;
        _time = time;
        _stateGate = stateGate;
        _nodeId = options.Value.NodeId;
        _logger = logger;
    }

    public async Task SyncAsync(CancellationToken ct = default)
    {
        var ids = await DiscoverAsync(ct);
        var missing = ids
            .Where(id => CommitId.Compare(id, _state.Watermark) > 0)
            .OrderBy(id => id, Comparer<string>.Create(CommitId.Compare))
            .ToArray();

        if (missing.Length == 0)
            return;

        var applied = 0;
        foreach (var id in missing)
        {
            ct.ThrowIfCancellationRequested();
            var data = await _reader.ReadFirstAsync(_keys.Commit(id), _registry.Healthy, async (bytes, token) =>
            {
                try
                {
                    using var cipher = new MemoryStream(bytes);
                    using var plain = new MemoryStream();
                    await _encryption.DecryptAsync(cipher, plain, token);
                    var candidate = JsonSerializer.Deserialize<Commit>(plain.ToArray(), VaultJson.Options);
                    return candidate?.Id == id;
                }
                catch (Exception)
                {
                    return false;
                }
            }, ct);
            if (data is null)
            {
                _diagnostics.ReportIssue(new VaultIssue(
                    _time.UtcNow, "CommitUnavailable", $"Commit {id} is not available from any provider.", id));
                continue;
            }

            try
            {
                using var cipher = new MemoryStream(data);
                using var plain = new MemoryStream();
                await _encryption.DecryptAsync(cipher, plain, ct);
                var commit = JsonSerializer.Deserialize<Commit>(plain.ToArray(), VaultJson.Options)
                             ?? throw new InvalidDataException("Empty commit.");
                if (commit.Id != id)
                    throw new InvalidDataException($"Commit id mismatch: expected {id}, got {commit.Id}.");

                await _stateGate.WaitAsync(ct);
                try
                {
                    _state.Apply(commit);
                    await _stateStore.SaveAsync(_state, _nodeId, ct);
                }
                finally
                {
                    _stateGate.Release();
                }

                if (CommitId.TryParse(id, out var parsed))
                    _clock.Observe(parsed.Clock);
                applied++;
            }
            catch (Exception ex) when (ex is InvalidDataException or JsonException or AuthenticationTagMismatchException)
            {
                _diagnostics.ReportIssue(new VaultIssue(
                    _time.UtcNow, "CommitCorrupt", $"Commit {id} failed verification: {ex.Message}", id));
            }
        }

        if (applied > 0)
            _logger.LogInformation("Applied {Count} remote commit(s).", applied);
    }

    private async Task<HashSet<string>> DiscoverAsync(CancellationToken ct)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var provider in _registry.Healthy)
        {
            try
            {
                await foreach (var info in provider.ListAsync(_keys.CommitPrefix, ct))
                {
                    var id = ObjectKeyFactory.CommitIdFromKey(info.Key);
                    if (CommitId.TryParse(id, out _))
                        ids.Add(id);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _registry.Report(provider.Id, false);
                _diagnostics.ReportIssue(new VaultIssue(
                    _time.UtcNow, "ProviderListFailed", $"Cannot list commits on {provider.Id}: {ex.Message}"));
            }
        }
        return ids;
    }
}
