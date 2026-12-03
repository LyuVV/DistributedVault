using System.Text.Json;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal enum PendingKind
{
    Data = 0,
    Commit = 1
}

internal sealed class PendingWrite
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string GroupId { get; set; } = string.Empty;
    public PendingKind Kind { get; set; }
    public string ProviderId { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public string SourcePath { get; set; } = string.Empty;
    public string DataKey { get; set; } = string.Empty;
    public int Attempts { get; set; }
    public DateTimeOffset NextRetryAt { get; set; }
    public string? LastError { get; set; }
}

internal sealed class PendingReplicationStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<PendingWrite> _items = [];

    public PendingReplicationStore(IOptions<VaultOptions> options)
    {
        _path = options.Value.PendingWritesPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        Load();
    }

    public int Count
    {
        get
        {
            lock (_items)
                return _items.Count;
        }
    }

    public IReadOnlyList<PendingWrite> Snapshot()
    {
        lock (_items)
            return [.. _items];
    }

    public Task AddRangeAsync(IEnumerable<PendingWrite> writes, CancellationToken ct = default)
    {
        lock (_items)
            _items.AddRange(writes);
        return PersistAsync(ct);
    }

    public Task RemoveAsync(string id, CancellationToken ct = default)
    {
        lock (_items)
            _items.RemoveAll(x => x.Id == id);
        return PersistAsync(ct);
    }

    public Task UpdateAsync(PendingWrite write, CancellationToken ct = default)
    {
        lock (_items)
        {
            var index = _items.FindIndex(x => x.Id == write.Id);
            if (index >= 0)
                _items[index] = write;
        }
        return PersistAsync(ct);
    }

    public IReadOnlyList<PendingWrite> Due(DateTimeOffset now, int limit)
    {
        lock (_items)
            return _items
                .Where(x => x.NextRetryAt <= now)
                .OrderBy(x => x.Kind)
                .ThenBy(x => x.NextRetryAt)
                .Take(limit)
                .ToArray();
    }

    public bool HasGroup(string groupId)
    {
        lock (_items)
            return _items.Any(x => x.GroupId == groupId);
    }

    public IReadOnlyList<PendingWrite> PendingData(string groupId)
    {
        lock (_items)
            return _items
                .Where(x => x.GroupId == groupId && x.Kind == PendingKind.Data)
                .ToArray();
    }

    public bool HasDue(DateTimeOffset now)
    {
        lock (_items)
            return _items.Any(x => x.NextRetryAt <= now);
    }

    public Task ResetAllAsync(CancellationToken ct = default)
    {
        lock (_items)
        {
            foreach (var item in _items)
            {
                item.Attempts = 0;
                item.NextRetryAt = default;
                item.LastError = null;
            }
        }
        return PersistAsync(ct);
    }

    private void Load()
    {
        if (!File.Exists(_path))
            return;
        try
        {
            _items = JsonSerializer.Deserialize<List<PendingWrite>>(
                         File.ReadAllText(_path), VaultJson.Options) ?? [];
        }
        catch (JsonException)
        {
            _items = [];
        }
    }

    private async Task PersistAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            List<PendingWrite> snapshot;
            lock (_items)
                snapshot = [.. _items];

            var temp = _path + ".tmp";
            await using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                await JsonSerializer.SerializeAsync(stream, snapshot, VaultJson.Options, ct);
            File.Move(temp, _path, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }
}
