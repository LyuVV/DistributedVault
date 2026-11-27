using DistributedVault.Core;

namespace DistributedVault.Engine;

public sealed record VaultEntry(string Path, long Size, bool IsDirectory);

public sealed record WriteOptions(WritePolicy? Policy = null);

public interface IVault : IAsyncDisposable
{
    ValueTask WriteFileAsync(string path, Stream content, WriteOptions? options = null, CancellationToken ct = default);

    ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct = default);

    ValueTask DeleteAsync(string path, DeleteOptions? options = null, CancellationToken ct = default);

    ValueTask CreateDirectoryAsync(string path, CancellationToken ct = default);

    IAsyncEnumerable<VaultEntry> ListAsync(string path = "", CancellationToken ct = default);

    ValueTask SyncAsync(CancellationToken ct = default);

    ValueTask RepairAsync(CancellationToken ct = default);

    /// <summary>Waits until all locally pending writes are replicated or the timeout expires.</summary>
    ValueTask FlushAsync(TimeSpan? timeout = null, CancellationToken ct = default);

    /// <summary>Re-enables replication records that were parked with a deferred retry time.</summary>
    ValueTask RetryPendingAsync(CancellationToken ct = default);

    ValueTask<VaultStatus> GetStatusAsync(CancellationToken ct = default);

    event EventHandler<VaultChangedEventArgs>? Changed;

    event EventHandler<VaultIssueEventArgs>? IssueDetected;
}

public sealed record DeleteOptions(WritePolicy? Policy = null);

public sealed record VaultChangedEventArgs(string Path, DateTimeOffset At);

public sealed record VaultIssueEventArgs(VaultIssue Issue);
