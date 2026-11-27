namespace DistributedVault.Encryption;

public sealed class EncryptionOptions
{
    public const string DefaultKeyId = "default";

    /// <summary>Base64url key identifier embedded in every container.</summary>
    public string KeyId { get; set; } = DefaultKeyId;

    /// <summary>Base64 salt used by the key derivation function.</summary>
    public string Salt { get; set; } = string.Empty;

    /// <summary>PBKDF2 iteration count. 600000 is the OWASP 2023 recommendation for SHA-512.</summary>
    public int Iterations { get; set; } = 600_000;

    /// <summary>Optional 32-byte master key (base64). When set, the passphrase is ignored.</summary>
    public string? MasterKey { get; set; }

    public int ChunkSize { get; set; } = 1024 * 1024;
}
