using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Encryption;

/// <summary>
/// AES-256-GCM envelope encryption. A random data encryption key is wrapped by the master key,
/// allowing future key rotation without re-encrypting the payload.
/// </summary>
public sealed class EnvelopeEncryptionProvider : IEncryptionProvider
{
    private static readonly byte[] Magic = "DVC1"u8.ToArray();
    private const byte FormatVersion = 1;
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int LengthPrefixSize = 4;

    private readonly byte[] _masterKey;
    private readonly byte[] _keyId;
    private readonly int _chunkSize;

    public EnvelopeEncryptionProvider(IOptions<EncryptionOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var value = options.Value;

        var configuredKey = string.IsNullOrWhiteSpace(value.MasterKey)
            ? Environment.GetEnvironmentVariable("DV_VAULT_KEY")
            : value.MasterKey;

        if (!string.IsNullOrWhiteSpace(configuredKey))
        {
            _masterKey = Decode(configuredKey, "DV_VAULT_KEY");
            if (_masterKey.Length != KeySize)
                throw new InvalidOperationException(
                    $"DV_VAULT_KEY must decode to exactly 32 bytes, got {_masterKey.Length}. " +
                    "Generate a valid key with: DistributedVault.Cli.exe keygen");
        }
        else
        {
            var passphrase = Environment.GetEnvironmentVariable("DV_VAULT_PASSPHRASE");
            if (string.IsNullOrWhiteSpace(passphrase))
                throw new InvalidOperationException(
                    "Set DV_VAULT_PASSPHRASE plus DV_VAULT_SALT, or provide a 32-byte DV_VAULT_KEY.");
            var configuredSalt = string.IsNullOrWhiteSpace(value.Salt)
                ? Environment.GetEnvironmentVariable("DV_VAULT_SALT")
                : value.Salt;
            if (string.IsNullOrWhiteSpace(configuredSalt))
                throw new InvalidOperationException("DV_VAULT_SALT is required when using a passphrase.");

            var salt = Decode(configuredSalt, "DV_VAULT_SALT");
            _masterKey = Rfc2898DeriveBytes.Pbkdf2(
                passphrase, salt, value.Iterations, HashAlgorithmName.SHA512, KeySize);
        }

        _keyId = Encoding.UTF8.GetBytes(value.KeyId);
        if (_keyId.Length > byte.MaxValue)
            throw new InvalidOperationException("The key identifier is too long.");

        _chunkSize = value.ChunkSize > 0 ? value.ChunkSize : 1024 * 1024;
    }

    private static byte[] Decode(string value, string variableName)
    {
        try
        {
            return Convert.FromBase64String(value.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                $"{variableName} is not valid base64. Generate a key with: DistributedVault.Cli.exe keygen",
                ex);
        }
    }

    public async Task EncryptAsync(Stream plaintext, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(plaintext);
        ArgumentNullException.ThrowIfNull(destination);

        var dataKey = RandomNumberGenerator.GetBytes(KeySize);
        var baseNonce = RandomNumberGenerator.GetBytes(NonceSize);
        var wrappedKey = WrapKey(dataKey);

        await destination.WriteAsync(Magic, ct);
        destination.WriteByte(FormatVersion);
        destination.WriteByte((byte)_keyId.Length);
        await destination.WriteAsync(_keyId, ct);
        WriteInt32(destination, wrappedKey.Length);
        await destination.WriteAsync(wrappedKey, ct);
        await destination.WriteAsync(baseNonce, ct);
        WriteInt32(destination, _chunkSize);

        var buffer = new byte[_chunkSize];
        var counter = 0u;
        while (true)
        {
            var read = await ReadAtMostAsync(plaintext, buffer, ct);
            if (read == 0)
                break;

            var nonce = DeriveNonce(baseNonce, counter++);
            var cipher = new byte[read + TagSize];
            using (var aes = new AesGcm(dataKey, TagSize))
                aes.Encrypt(nonce, buffer.AsSpan(0, read), cipher.AsSpan(0, read), cipher.AsSpan(read), default);

            WriteInt32(destination, cipher.Length);
            await destination.WriteAsync(cipher, ct);
        }

        CryptographicOperations.ZeroMemory(dataKey);
    }

    public async Task DecryptAsync(Stream source, Stream destination, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);

        var magic = await ReadExactlyAsync(source, Magic.Length, ct);
        if (!magic.AsSpan().SequenceEqual(Magic))
            throw new InvalidDataException("The object is not a DistributedVault container.");

        if (await ReadByteAsync(source, ct) != FormatVersion)
            throw new InvalidDataException("Unsupported container version.");

        var keyIdLength = await ReadByteAsync(source, ct);
        await ReadExactlyAsync(source, keyIdLength, ct); // key id is informational in phase 1

        var wrappedLength = ReadInt32(await ReadExactlyAsync(source, LengthPrefixSize, ct));
        var wrappedKey = await ReadExactlyAsync(source, wrappedLength, ct);
        var baseNonce = await ReadExactlyAsync(source, NonceSize, ct);
        var chunkSize = ReadInt32(await ReadExactlyAsync(source, LengthPrefixSize, ct));
        if (chunkSize <= 0 || chunkSize > 64 * 1024 * 1024)
            throw new InvalidDataException("Invalid chunk size in container header.");

        var dataKey = UnwrapKey(wrappedKey);
        try
        {
            var counter = 0u;
            while (true)
            {
                var prefix = await ReadExactlyAsync(source, LengthPrefixSize, ct, allowEndOfStream: true);
                if (prefix.Length == 0)
                    break;
                if (prefix.Length != LengthPrefixSize)
                    throw new InvalidDataException("Truncated container.");

                var cipherLength = ReadInt32(prefix);
                if (cipherLength < TagSize || cipherLength > chunkSize + TagSize)
                    throw new InvalidDataException("Invalid chunk length in container.");

                var cipher = await ReadExactlyAsync(source, cipherLength, ct);
                var plain = new byte[cipherLength - TagSize];
                var nonce = DeriveNonce(baseNonce, counter++);
                using (var aes = new AesGcm(dataKey, TagSize))
                    aes.Decrypt(nonce, cipher.AsSpan(0, plain.Length), cipher.AsSpan(plain.Length), plain, default);

                await destination.WriteAsync(plain, ct);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }
    }

    private byte[] WrapKey(byte[] dataKey)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[dataKey.Length + TagSize];
        using var aes = new AesGcm(_masterKey, TagSize);
        aes.Encrypt(nonce, dataKey, cipher.AsSpan(0, dataKey.Length), cipher.AsSpan(dataKey.Length), default);
        return [.. nonce, .. cipher];
    }

    private byte[] UnwrapKey(byte[] wrapped)
    {
        if (wrapped.Length != NonceSize + KeySize + TagSize)
            throw new InvalidDataException("Invalid wrapped data key.");

        var plain = new byte[KeySize];
        using var aes = new AesGcm(_masterKey, TagSize);
        aes.Decrypt(
            wrapped.AsSpan(0, NonceSize),
            wrapped.AsSpan(NonceSize, KeySize),
            wrapped.AsSpan(NonceSize + KeySize, TagSize),
            plain,
            default);
        return plain;
    }

    private static byte[] DeriveNonce(byte[] baseNonce, uint counter)
    {
        var nonce = (byte[])baseNonce.Clone();
        var encoded = BinaryPrimitives.ReadUInt32LittleEndian(baseNonce.AsSpan(NonceSize - 4));
        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(NonceSize - 4), encoded + counter);
        return nonce;
    }

    private static void WriteInt32(Stream stream, int value)
    {
        Span<byte> buffer = stackalloc byte[LengthPrefixSize];
        BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
        stream.Write(buffer);
    }

    private static int ReadInt32(byte[] bytes) => BinaryPrimitives.ReadInt32LittleEndian(bytes);

    private static async Task<int> ReadAtMostAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
                break;
            total += read;
        }
        return total;
    }

    private static async Task<byte[]> ReadExactlyAsync(
        Stream stream, int count, CancellationToken ct, bool allowEndOfStream = false)
    {
        var buffer = new byte[count];
        var total = 0;
        while (total < count)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
            {
                if (allowEndOfStream && total == 0)
                    return [];
                throw new InvalidDataException("Truncated container.");
            }
            total += read;
        }
        return buffer;
    }

    private static async Task<byte> ReadByteAsync(Stream stream, CancellationToken ct)
    {
        var value = await ReadExactlyAsync(stream, 1, ct);
        return value[0];
    }
}
