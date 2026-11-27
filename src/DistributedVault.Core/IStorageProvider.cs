namespace DistributedVault.Core;

/// <summary>
/// Abstraction over a cloud or local blob store. Implementations must be safe to call concurrently.
/// </summary>
public interface IStorageProvider : IAsyncDisposable
{
    string Id { get; }

    ProviderCapabilities Capabilities { get; }

    Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default);

    Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default);

    Task DeleteAsync(ObjectKey key, CancellationToken ct = default);

    IAsyncEnumerable<StoredObjectInfo> ListAsync(ObjectPrefix prefix, CancellationToken ct = default);

    Task<bool> ExistsAsync(ObjectKey key, CancellationToken ct = default);
}
