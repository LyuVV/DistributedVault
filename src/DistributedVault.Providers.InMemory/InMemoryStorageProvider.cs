using System.Runtime.CompilerServices;
using DistributedVault.Core;

namespace DistributedVault.Providers.InMemory;

/// <summary>In-memory provider with optional fault hooks for deterministic tests.</summary>
public sealed class InMemoryStorageProvider : IStorageProvider
{
    private readonly Dictionary<string, byte[]> _objects = new(StringComparer.Ordinal);
    private readonly object _sync = new();

    public string Id { get; init; } = "in-memory";

    public ProviderCapabilities Capabilities { get; init; } = new();

    public TimeSpan GetLatency { get; set; }

    public Func<ObjectKey, Exception?>? PutFailureHook { get; set; }
    public Func<ObjectKey, Exception?>? GetFailureHook { get; set; }
    public Func<ObjectKey, Exception?>? DeleteFailureHook { get; set; }
    public Func<ObjectKey, Exception?>? ListFailureHook { get; set; }

    public int Count
    {
        get { lock (_sync) return _objects.Count; }
    }

    public async Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default)
    {
        ThrowIfFailed(PutFailureHook, key);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        lock (_sync)
            _objects[key.Value] = buffer.ToArray();
    }

    public async Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default)
    {
        ThrowIfFailed(GetFailureHook, key);
        if (GetLatency > TimeSpan.Zero)
            await Task.Delay(GetLatency, ct);

        byte[] data;
        lock (_sync)
        {
            if (!_objects.TryGetValue(key.Value, out data!))
                throw new FileNotFoundException("Object not found.", key.Value);
        }
        await destination.WriteAsync(data, ct);
    }

    public Task DeleteAsync(ObjectKey key, CancellationToken ct = default)
    {
        ThrowIfFailed(DeleteFailureHook, key);
        lock (_sync)
            _objects.Remove(key.Value);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredObjectInfo> ListAsync(
        ObjectPrefix prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        ThrowIfFailed(ListFailureHook, ObjectKey.From(prefix.Value));

        KeyValuePair<string, byte[]>[] snapshot;
        lock (_sync)
            snapshot = _objects.Where(x => x.Key.StartsWith(prefix.Value, StringComparison.Ordinal)).ToArray();

        foreach (var item in snapshot)
        {
            ct.ThrowIfCancellationRequested();
            yield return new StoredObjectInfo(ObjectKey.From(item.Key), item.Value.Length, DateTimeOffset.UtcNow);
        }

        await Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(ObjectKey key, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        lock (_sync)
            return Task.FromResult(_objects.ContainsKey(key.Value));
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static void ThrowIfFailed(Func<ObjectKey, Exception?>? hook, ObjectKey key)
    {
        if (hook?.Invoke(key) is { } error)
            throw error;
    }
}
