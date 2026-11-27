using DistributedVault.Core;

namespace DistributedVault.Engine.Services;

/// <summary>Downloads an object from every candidate and uses the first valid response.</summary>
internal sealed class RaceReader
{
    public async Task<byte[]?> ReadFirstAsync(
        ObjectKey key,
        IEnumerable<IStorageProvider> providers,
        Func<byte[], CancellationToken, Task<bool>>? validate = null,
        CancellationToken ct = default)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var tasks = providers.Select(provider => DownloadAsync(provider, key, validate, linked.Token)).ToArray();
        if (tasks.Length == 0)
            return null;

        byte[]? winner = null;
        var remaining = tasks.ToList();
        while (remaining.Count > 0)
        {
            var completed = await Task.WhenAny(remaining);
            remaining.Remove(completed);
            var result = await completed;
            if (result is null)
                continue;
            winner = result;
            break;
        }

        linked.Cancel();
        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Expected for the losing sources.
        }

        return winner;
    }

    private static async Task<byte[]?> DownloadAsync(
        IStorageProvider provider,
        ObjectKey key,
        Func<byte[], CancellationToken, Task<bool>>? validate,
        CancellationToken ct)
    {
        try
        {
            using var buffer = new MemoryStream();
            await provider.GetAsync(key, buffer, ct);
            var data = buffer.ToArray();
            return validate is null || await validate(data, ct) ? data : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
