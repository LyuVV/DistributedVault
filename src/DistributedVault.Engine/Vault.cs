using System.Security.Cryptography;
using System.Text.Json;
using DistributedVault.Core;
using DistributedVault.Engine.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine;

internal sealed class Vault : IVault
{
    private readonly VaultOptions _options;
    private readonly string _nodeId;
    private readonly IEncryptionProvider _encryption;
    private readonly VaultState _state;
    private readonly LocalStateStore _stateStore;
    private readonly PendingReplicationStore _outbox;
    private readonly OutboxProcessor _outboxProcessor;
    private readonly ReplicationPlanner _planner;
    private readonly ProviderRegistry _registry;
    private readonly ReplicationExecutor _executor;
    private readonly ObjectKeyFactory _keys;
    private readonly LamportClock _clock;
    private readonly SemaphoreSlim _stateGate;
    private readonly ITimeProvider _time;
    private readonly VaultDiagnostics _diagnostics;
    private readonly SyncService _sync;
    private readonly RepairService _repair;
    private readonly ReadService _reader;
    private readonly ILogger<Vault> _logger;

    public Vault(
        IOptions<VaultOptions> options,
        IEncryptionProvider encryption,
        VaultState state,
        LocalStateStore stateStore,
        PendingReplicationStore outbox,
        OutboxProcessor outboxProcessor,
        ReplicationPlanner planner,
        ProviderRegistry registry,
        ReplicationExecutor executor,
        ObjectKeyFactory keys,
        LamportClock clock,
        SemaphoreSlim stateGate,
        ITimeProvider time,
        VaultDiagnostics diagnostics,
        SyncService sync,
        RepairService repair,
        ReadService reader,
        ILogger<Vault> logger)
    {
        _options = options.Value;
        _nodeId = _options.NodeId;
        _encryption = encryption;
        _state = state;
        _stateStore = stateStore;
        _outbox = outbox;
        _outboxProcessor = outboxProcessor;
        _planner = planner;
        _registry = registry;
        _executor = executor;
        _keys = keys;
        _clock = clock;
        _stateGate = stateGate;
        _time = time;
        _diagnostics = diagnostics;
        _sync = sync;
        _repair = repair;
        _reader = reader;
        _logger = logger;

        var snapshot = _stateStore.Load();
        if (snapshot is not null)
        {
            _state.Restore(snapshot.Entries, snapshot.KnownCommits, snapshot.Watermark);
            if (CommitId.TryParse(snapshot.Watermark, out var parsed))
                _clock.Observe(parsed.Clock);
        }

        Directory.CreateDirectory(Path.GetFullPath(_options.StagingPath));
        _diagnostics.IssueDetected += OnIssueDetected;
    }

    public event EventHandler<VaultChangedEventArgs>? Changed;

    public event EventHandler<VaultIssueEventArgs>? IssueDetected;

    public async ValueTask WriteFileAsync(
        string path,
        Stream content,
        WriteOptions? options = null,
        CancellationToken ct = default)
    {
        var normalized = VaultPath.Normalize(path);
        var policy = options?.Policy ?? _options.WritePolicy;
        var staged = await StageDataAsync(content, ct);

        var commitId = new CommitId(_clock.Next(), _nodeId);
        var commit = new Commit
        {
            Id = commitId.ToKeyPart(),
            CreatedAt = _time.UtcNow,
            Changes =
            [
                new Change
                {
                    Path = normalized,
                    Kind = ChangeKind.Upsert,
                    Entry = new FileEntry
                    {
                        ContainerHash = staged.Hash,
                        Size = staged.Size,
                        PlainSha256 = staged.PlainHash,
                        Version = commitId.ToKeyPart()
                    }
                }
            ]
        };

        await PublishAsync(commit, _keys.Data(staged.Hash), staged.Path, policy, ct);
        Changed?.Invoke(this, new VaultChangedEventArgs(normalized, _time.UtcNow));
    }

    public async ValueTask<Stream> OpenReadAsync(string path, CancellationToken ct = default) =>
        await _reader.OpenReadAsync(path, ct);

    public async ValueTask DeleteAsync(string path, DeleteOptions? options = null, CancellationToken ct = default)
    {
        var normalized = VaultPath.Normalize(path);
        var commitId = new CommitId(_clock.Next(), _nodeId);
        var commit = new Commit
        {
            Id = commitId.ToKeyPart(),
            CreatedAt = _time.UtcNow,
            Changes = [new Change { Path = normalized, Kind = ChangeKind.Delete }]
        };

        await PublishAsync(commit, default, string.Empty, options?.Policy ?? _options.WritePolicy, ct);
        Changed?.Invoke(this, new VaultChangedEventArgs(normalized, _time.UtcNow));
    }

    public async ValueTask CreateDirectoryAsync(string path, CancellationToken ct = default)
    {
        var normalized = VaultPath.Normalize(path);
        var commitId = new CommitId(_clock.Next(), _nodeId);
        var commit = new Commit
        {
            Id = commitId.ToKeyPart(),
            CreatedAt = _time.UtcNow,
            Changes =
            [
                new Change
                {
                    Path = normalized,
                    Kind = ChangeKind.Upsert,
                    Entry = new FileEntry { IsDirectory = true, Version = commitId.ToKeyPart() }
                }
            ]
        };

        await PublishAsync(commit, default, string.Empty, _options.WritePolicy, ct);
        Changed?.Invoke(this, new VaultChangedEventArgs(normalized, _time.UtcNow));
    }

    public async IAsyncEnumerable<VaultEntry> ListAsync(
        string path = "",
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await _sync.SyncAsync(ct);
        foreach (var pair in _state.List(path))
        {
            ct.ThrowIfCancellationRequested();
            yield return new VaultEntry(pair.Key, pair.Value.Size, pair.Value.IsDirectory);
        }
    }

    public async ValueTask SyncAsync(CancellationToken ct = default) => await _sync.SyncAsync(ct);

    public async ValueTask RepairAsync(CancellationToken ct = default) => await _repair.RepairAsync(ct);

    public async ValueTask FlushAsync(TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var deadline = _time.UtcNow + (timeout ?? TimeSpan.FromMinutes(2));
        while (_outbox.HasDue(_time.UtcNow) && _time.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            await _outboxProcessor.ProcessOnceAsync(ct);
            if (_outbox.HasDue(_time.UtcNow))
                await Task.Delay(200, ct);
        }

        if (_outbox.HasDue(_time.UtcNow))
        {
            var due = _outbox.Due(_time.UtcNow, int.MaxValue).Count;
            throw new TimeoutException($"{due} pending write(s) could not be replicated before the timeout.");
        }
    }

    public async ValueTask RetryPendingAsync(CancellationToken ct = default) =>
        await _outbox.ResetAllAsync(ct);

    public ValueTask<VaultStatus> GetStatusAsync(CancellationToken ct = default) =>
        ValueTask.FromResult(new VaultStatus(
            _state.Watermark,
            _state.List().Count(),
            _outbox.Count,
            _registry.Healthy.Count,
            _diagnostics.RecentIssues));

    public ValueTask DisposeAsync()
    {
        _diagnostics.IssueDetected -= OnIssueDetected;
        _stateGate.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task PublishAsync(
        Commit commit,
        ObjectKey dataKey,
        string dataPath,
        WritePolicy policy,
        CancellationToken ct)
    {
        var commitPath = await StageCommitAsync(commit, ct);
        var targets = string.IsNullOrEmpty(dataKey.Value)
            ? _planner.Select(_keys.Commit(commit.Id))
            : _planner.Select(dataKey);

        var writes = targets.SelectMany(target => new[]
        {
            new PendingWrite
            {
                GroupId = commit.Id,
                Kind = PendingKind.Data,
                ProviderId = target,
                Key = dataKey.Value,
                SourcePath = dataPath,
                DataKey = dataKey.Value
            },
            new PendingWrite
            {
                GroupId = commit.Id,
                Kind = PendingKind.Commit,
                ProviderId = target,
                Key = _keys.Commit(commit.Id).Value,
                SourcePath = commitPath,
                DataKey = dataKey.Value
            }
        }).Where(w => w.Kind == PendingKind.Commit || !string.IsNullOrEmpty(w.Key)).ToArray();

        await _outbox.AddRangeAsync(writes, ct);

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

        if (policy != WritePolicy.Async)
            await ExecuteInlineAsync(writes, targets.Count, policy, ct);
    }

    private async Task ExecuteInlineAsync(
        IReadOnlyList<PendingWrite> writes,
        int replicaCount,
        WritePolicy policy,
        CancellationToken ct)
    {
        var required = policy == WritePolicy.All ? replicaCount : Math.Max(1, replicaCount / 2 + 1);
        var dataWrites = writes.Where(w => w.Kind == PendingKind.Data).ToArray();
        var commitWrites = writes.Where(w => w.Kind == PendingKind.Commit).ToArray();
        var dataAcks = await ExecuteGroupAsync(dataWrites, required, ct);

        if (dataWrites.Length > 0 && dataAcks == 0)
        {
            _diagnostics.ReportIssue(new VaultIssue(
                _time.UtcNow, "ReplicationUnavailable",
                "The write was stored locally but no replica accepted the data container."));
            return;
        }

        await ExecuteGroupAsync(commitWrites, required, ct);
    }

    private async Task<int> ExecuteGroupAsync(
        IReadOnlyList<PendingWrite> writes,
        int required,
        CancellationToken ct)
    {
        if (writes.Count == 0)
            return 0;

        var tasks = writes.Select(async write =>
        {
            try
            {
                await _executor.ExecuteAsync(write, ct);
                await _outbox.RemoveAsync(write.Id, ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                write.Attempts++;
                write.LastError = ex.Message;
                await _outbox.UpdateAsync(write, ct);
                return false;
            }
        }).ToArray();

        var successes = 0;
        var remaining = tasks.ToList();
        while (successes < required && remaining.Count > 0)
        {
            var completed = await Task.WhenAny(remaining);
            remaining.Remove(completed);
            if (await completed)
                successes++;
        }
        return successes;
    }

    private async Task<(string Hash, string PlainHash, long Size, string Path)> StageDataAsync(
        Stream content,
        CancellationToken ct)
    {
        var staging = Path.GetFullPath(_options.StagingPath);
        var plainDir = Path.Combine(staging, "plain");
        var dataDir = Path.Combine(staging, "data");
        Directory.CreateDirectory(plainDir);
        Directory.CreateDirectory(dataDir);

        var plainPath = Path.Combine(plainDir, Guid.NewGuid().ToString("N"));
        try
        {
            await using (var plain = new FileStream(plainPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await content.CopyToAsync(plain, ct);

            var fileInfo = new FileInfo(plainPath);
            var plainHash = Convert.ToHexString(await ComputeHashAsync(plainPath, ct));

            var temporary = Path.Combine(dataDir, "tmp-" + Guid.NewGuid().ToString("N"));
            try
            {
                await using (var source = new FileStream(plainPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true))
                await using (var destination = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                    await _encryption.EncryptAsync(source, destination, ct);

                var hash = Convert.ToHexString(await ComputeHashAsync(temporary, ct));
                var finalPath = Path.Combine(dataDir, hash);
                if (!File.Exists(finalPath))
                    File.Move(temporary, finalPath, overwrite: true);
                else
                    File.Delete(temporary);

                return (hash, plainHash, fileInfo.Length, finalPath);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
        finally
        {
            if (File.Exists(plainPath))
                File.Delete(plainPath);
        }
    }

    private async Task<string> StageCommitAsync(Commit commit, CancellationToken ct)
    {
        var directory = Path.Combine(Path.GetFullPath(_options.StagingPath), "commit");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, commit.Id);
        if (File.Exists(path))
            return path;

        var bytes = JsonSerializer.SerializeToUtf8Bytes(commit, VaultJson.Options);
        await using var destination = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        using var source = new MemoryStream(bytes);
        await _encryption.EncryptAsync(source, destination, ct);
        return path;
    }

    private void OnIssueDetected(object? sender, VaultIssueEventArgs e) => IssueDetected?.Invoke(this, e);

    private static async Task<byte[]> ComputeHashAsync(string path, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        return await SHA256.HashDataAsync(stream, ct);
    }
}
