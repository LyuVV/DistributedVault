namespace DistributedVault.Core;

/// <summary>Streaming envelope encryption. The caller owns all streams.</summary>
public interface IEncryptionProvider
{
    Task EncryptAsync(Stream plaintext, Stream destination, CancellationToken ct = default);

    Task DecryptAsync(Stream source, Stream destination, CancellationToken ct = default);
}
