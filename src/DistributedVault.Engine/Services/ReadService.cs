using System.Security.Cryptography;
using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

internal sealed class ReadService
{
    private readonly VaultState _state;
    private readonly ProviderRegistry _registry;
    private readonly ObjectKeyFactory _keys;
    private readonly RaceReader _reader;
    private readonly IEncryptionProvider _encryption;
    private readonly IVaultDiagnostics _diagnostics;
    private readonly ITimeProvider _time;
    private readonly IReadOnlyList<string> _preferredProviders;

    public ReadService(
        VaultState state,
        ProviderRegistry registry,
        ObjectKeyFactory keys,
        RaceReader reader,
        IEncryptionProvider encryption,
        IVaultDiagnostics diagnostics,
        ITimeProvider time,
        IOptions<VaultOptions> options)
    {
        _state = state;
        _registry = registry;
        _keys = keys;
        _reader = reader;
        _encryption = encryption;
        _diagnostics = diagnostics;
        _time = time;
        _preferredProviders = options.Value.Providers.Select(p => p.Id).ToArray();
    }

    public async Task<Stream> OpenReadAsync(string path, CancellationToken ct = default)
    {
        var entry = _state.Get(path)
                    ?? throw new FileNotFoundException("The file does not exist in the vault.", path);
        if (entry.IsDirectory)
            throw new UnauthorizedAccessException($" '{path}' is a directory.");

        var candidates = _registry.Healthy
            .OrderBy(p => Array.IndexOf(_preferredProviders.ToArray(), p.Id))
            .ToArray();

        var chunks = entry.Chunks is { Count: > 0 }
            ? entry.Chunks
            : [new FileChunk { Hash = entry.ContainerHash, PlainSize = entry.Size }];

        var result = new MemoryStream();
        foreach (var chunk in chunks)
        {
            ct.ThrowIfCancellationRequested();
            var key = _keys.Data(chunk.Hash);
            var data = await _reader.ReadFirstAsync(key, candidates, (bytes, _) =>
            {
                var hash = Convert.ToHexString(SHA256.HashData(bytes));
                if (string.Equals(hash, chunk.Hash, StringComparison.OrdinalIgnoreCase))
                    return Task.FromResult(true);

                _diagnostics.ReportIssue(new VaultIssue(
                    _time.UtcNow, "IntegrityFailure", $"Replica of '{path}' has an unexpected checksum.", key.Value));
                return Task.FromResult(false);
            }, ct) ?? throw new IOException($"No valid replica of chunk {chunk.Hash} of '{path}' is available.");

            using var cipher = new MemoryStream(data);
            var plain = new MemoryStream();
            await _encryption.DecryptAsync(cipher, plain, ct);
            if (plain.Length != chunk.PlainSize)
                throw new InvalidDataException($"Chunk {chunk.Hash} of '{path}' has an unexpected length.");
            plain.Position = 0;
            await plain.CopyToAsync(result, ct);
        }

        var plainHash = Convert.ToHexString(SHA256.HashData(result.ToArray()));
        if (!string.Equals(plainHash, entry.PlainSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"The decrypted content of '{path}' does not match the vault state.");

        result.Position = 0;
        return result;
    }
}
