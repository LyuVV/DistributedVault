using System.Runtime.CompilerServices;
using DistributedVault.Core;

namespace DistributedVault.Providers.LocalFileSystem;

public sealed class LocalFileSystemStorageProvider : IStorageProvider
{
    private readonly IProviderSettings _settings;

    public LocalFileSystemStorageProvider(IProviderSettings settings, string id = "local")
    {
        _settings = settings;
        Id = id;
    }

    public string Id { get; }

    public ProviderCapabilities Capabilities { get; } = new(long.MaxValue / 2);

    public async Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default)
    {
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            await using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                await content.CopyToAsync(file, ct);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }

    public async Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default)
    {
        var path = Resolve(key);
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true);
        await file.CopyToAsync(destination, ct);
    }

    public Task DeleteAsync(ObjectKey key, CancellationToken ct = default)
    {
        var path = Resolve(key);
        if (File.Exists(path))
            File.Delete(path);
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<StoredObjectInfo> ListAsync(
        ObjectPrefix prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var root = Path.GetFullPath(_settings.GetRoot(Id));
        if (!Directory.Exists(root))
            yield break;

        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories);
        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            var key = Path.GetRelativePath(root, file).Replace('\\', '/');
            if (!key.StartsWith(prefix.Value, StringComparison.Ordinal))
                continue;

            var info = new FileInfo(file);
            yield return new StoredObjectInfo(ObjectKey.From(key), info.Length, info.LastWriteTimeUtc);
        }

        await Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(ObjectKey key, CancellationToken ct = default) =>
        Task.FromResult(File.Exists(Resolve(key)));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private string Resolve(ObjectKey key)
    {
        var root = Path.GetFullPath(_settings.GetRoot(Id));
        var segments = key.Value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".." || s.Contains('\\')))
            throw new ArgumentException("Invalid object key.", nameof(key));

        var path = Path.GetFullPath(Path.Combine(root, Path.Combine(segments)));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Object key escapes the provider root.", nameof(key));
        return path;
    }
}
