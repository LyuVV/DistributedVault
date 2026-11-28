using DistributedVault.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

/// <summary>Drives pending replications. Shared by the background worker and IVault.FlushAsync.</summary>
internal sealed class OutboxProcessor
{
    private readonly PendingReplicationStore _outbox;
    private readonly ReplicationExecutor _executor;
    private readonly ProviderRegistry _registry;
    private readonly ReplicationPlanner _planner;
    private readonly IVaultDiagnostics _diagnostics;
    private readonly ITimeProvider _time;
    private readonly VaultOptions _options;
    private readonly ILogger<OutboxProcessor> _logger;

    public OutboxProcessor(
        PendingReplicationStore outbox,
        ReplicationExecutor executor,
        ProviderRegistry registry,
        ReplicationPlanner planner,
        IVaultDiagnostics diagnostics,
        ITimeProvider time,
        IOptions<VaultOptions> options,
        ILogger<OutboxProcessor> logger)
    {
        _outbox = outbox;
        _executor = executor;
        _registry = registry;
        _planner = planner;
        _diagnostics = diagnostics;
        _time = time;
        _options = options.Value;
        _logger = logger;
    }

    public async Task ProcessOnceAsync(CancellationToken ct = default)
    {
        foreach (var item in _outbox.Due(_time.UtcNow, _options.MaxConcurrentReplications))
        {
            ct.ThrowIfCancellationRequested();

            if (item.Kind == PendingKind.Commit && !await IsDataReadyAsync(item.GroupId, ct))
                continue;

            try
            {
                await _executor.ExecuteAsync(item, ct);
                await _outbox.RemoveAsync(item.Id, ct);

                if (!_outbox.HasGroup(item.GroupId))
                    CleanupStaging(item);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _registry.Report(item.ProviderId, false);
                item.Attempts++;
                item.LastError = ex.Message;
                var backoff = TimeSpan.FromTicks(_options.RetryBackoff.Ticks * Math.Min(item.Attempts, 10));
                item.NextRetryAt = _time.UtcNow + backoff;
                await _outbox.UpdateAsync(item, ct);

                if (item.Attempts > _options.MaxRetryAttempts)
                {
                    _diagnostics.ReportIssue(new VaultIssue(
                        _time.UtcNow, "ReplicationAbandoned",
                        $"Gave up replicating {item.Key} to {item.ProviderId}: {ex.Message}", item.Key));
                    item.NextRetryAt = _time.UtcNow + TimeSpan.FromHours(1);
                    await _outbox.UpdateAsync(item, ct);
                    _logger.LogWarning("Abandoned replication of {Key} to {Provider}: {Error}",
                        item.Key, item.ProviderId, ex.Message);
                }
            }
        }
    }

    /// <summary>A commit is published only when every one of its chunks exists somewhere.</summary>
    private async Task<bool> IsDataReadyAsync(string groupId, CancellationToken ct)
    {
        foreach (var pending in _outbox.PendingData(groupId))
        {
            var key = ObjectKey.From(pending.Key);
            var acknowledged = false;
            foreach (var providerId in _planner.Select(key))
            {
                if (!_registry.TryGet(providerId, out var provider))
                    continue;
                try
                {
                    if (await provider.ExistsAsync(key, ct))
                    {
                        acknowledged = true;
                        break;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _registry.Report(providerId, false);
                    _diagnostics.ReportIssue(new VaultIssue(
                        _time.UtcNow, "AckCheckFailed",
                        $"Cannot check {key.Value} on {providerId}: {ex.Message}", key.Value));
                }
            }

            if (!acknowledged)
                return false;
        }
        return true;
    }

    private void CleanupStaging(PendingWrite item)
    {
        var staging = Path.GetFullPath(_options.StagingPath);
        // Data staging files are content-addressed and may be shared by concurrent writes,
        // so they are kept and reclaimed by the staging cleanup policy.
        TryDelete(Path.Combine(staging, "commit", item.GroupId));
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException)
        {
            // The next iteration will retry.
        }
    }
}
