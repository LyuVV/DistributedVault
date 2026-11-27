using DistributedVault.Core;
using DistributedVault.Engine.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine;

internal sealed class ReplicationWorker : BackgroundService
{
    private readonly OutboxProcessor _outbox;
    private readonly SyncService _sync;
    private readonly RepairService _repair;
    private readonly IVaultDiagnostics _diagnostics;
    private readonly ITimeProvider _time;
    private readonly VaultOptions _options;
    private readonly ILogger<ReplicationWorker> _logger;

    public ReplicationWorker(
        OutboxProcessor outbox,
        SyncService sync,
        RepairService repair,
        IVaultDiagnostics diagnostics,
        ITimeProvider time,
        IOptions<VaultOptions> options,
        ILogger<ReplicationWorker> logger)
    {
        _outbox = outbox;
        _sync = sync;
        _repair = repair;
        _diagnostics = diagnostics;
        _time = time;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastSync = DateTimeOffset.MinValue;
        var lastRepair = DateTimeOffset.MinValue;

        while (!stoppingToken.IsCancellationRequested)
        {
            var now = _time.UtcNow;
            try
            {
                await _outbox.ProcessOnceAsync(stoppingToken);

                if (now - lastSync >= _options.SyncInterval)
                {
                    await _sync.SyncAsync(stoppingToken);
                    lastSync = now;
                }

                if (now - lastRepair >= _options.RepairInterval)
                {
                    await _repair.RepairAsync(stoppingToken);
                    CleanupStaging();
                    lastRepair = now;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _diagnostics.ReportIssue(new VaultIssue(
                    _time.UtcNow, "BackgroundFailure", $"Background worker failed: {ex.Message}"));
                _logger.LogError(ex, "Background worker iteration failed.");
            }

            try
            {
                await Task.Delay(1000, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private void CleanupStaging()
    {
        var staging = Path.GetFullPath(_options.StagingPath);
        var cutoff = _time.UtcNow - _options.OrphanRetention;
        foreach (var directory in new[] { "plain", "data", "commit" })
        {
            var path = Path.Combine(staging, directory);
            if (!Directory.Exists(path))
                continue;
            foreach (var file in Directory.EnumerateFiles(path))
            {
                if (File.GetLastWriteTimeUtc(file) < cutoff)
                {
                    try
                    {
                        File.Delete(file);
                    }
                    catch (IOException)
                    {
                        // The next iteration will retry.
                    }
                }
            }
        }
    }
}
