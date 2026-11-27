using System.Security.Cryptography;
using DistributedVault.Core;
using DistributedVault.Encryption;
using Microsoft.Extensions.Options;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class EncryptionTests
{
    private static EnvelopeEncryptionProvider CreateProvider() =>
        new(Options.Create(new EncryptionOptions
        {
            MasterKey = Convert.ToBase64String(Enumerable.Repeat((byte)11, 32).ToArray()),
            ChunkSize = 16
        }));

    [Fact]
    public async Task RoundTripPreservesMultiChunkPayload()
    {
        var provider = CreateProvider();
        var plaintext = Enumerable.Range(0, 100).Select(i => (byte)i).ToArray();
        using var plain = new MemoryStream(plaintext);
        using var cipher = new MemoryStream();

        await provider.EncryptAsync(plain, cipher);
        var encrypted = cipher.ToArray();

        Assert.NotEqual(plaintext, encrypted);
        Assert.True(encrypted.AsSpan().IndexOf(plaintext.AsSpan(0, 16)) < 0);

        using var source = new MemoryStream(encrypted);
        using var restored = new MemoryStream();
        await provider.DecryptAsync(source, restored);
        Assert.Equal(plaintext, restored.ToArray());
    }

    [Fact]
    public async Task TamperedCiphertextIsRejected()
    {
        var provider = CreateProvider();
        var plaintext = "confidential"u8.ToArray();
        using var plain = new MemoryStream(plaintext);
        using var cipher = new MemoryStream();
        await provider.EncryptAsync(plain, cipher);

        var tampered = cipher.ToArray();
        tampered[^1] ^= 0x01;

        using var source = new MemoryStream(tampered);
        using var restored = new MemoryStream();
        await Assert.ThrowsAnyAsync<CryptographicException>(() => provider.DecryptAsync(source, restored));
    }
}
