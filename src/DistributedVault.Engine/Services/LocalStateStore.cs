using System.Text.Json;
using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal sealed class StateSnapshot
{
    public string Watermark { get; set; } = string.Empty;
    public string NodeId { get; set; } = string.Empty;
    public Dictionary<string, FileEntry> Entries { get; set; } = new(StringComparer.Ordinal);
    public List<string> KnownCommits { get; set; } = [];
}

internal sealed class LocalStateStore
{
    private readonly string _path;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public LocalStateStore(IOptions<VaultOptions> options)
    {
        _path = options.Value.StatePath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
    }

    public StateSnapshot? Load()
    {
        if (!File.Exists(_path))
            return null;
        try
        {
            return JsonSerializer.Deserialize<StateSnapshot>(File.ReadAllText(_path), VaultJson.Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<StateSnapshot?> LoadAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (!File.Exists(_path))
                return null;

            await using var stream = File.OpenRead(_path);
            return await JsonSerializer.DeserializeAsync<StateSnapshot>(stream, VaultJson.Options, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveAsync(VaultState state, string nodeId, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var snapshot = new StateSnapshot
            {
                Watermark = state.Watermark,
                NodeId = nodeId,
                Entries = state.Entries.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
                KnownCommits = [.. state.KnownCommits]
            };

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
