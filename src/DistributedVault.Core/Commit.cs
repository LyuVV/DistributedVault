namespace DistributedVault.Core;

public enum ChangeKind
{
    Upsert = 0,
    Delete = 1
}

public sealed class FileChunk
{
    /// <summary>SHA-256 of the encrypted chunk; also the object key suffix.</summary>
    public string Hash { get; set; } = string.Empty;

    public long CipherSize { get; set; }

    public long PlainSize { get; set; }
}

public sealed class FileEntry
{
    /// <summary>First chunk hash. Kept for compatibility with single-container entries.</summary>
    public string ContainerHash { get; set; } = string.Empty;

    public long Size { get; set; }
    public string PlainSha256 { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public bool IsDeleted { get; set; }

    /// <summary>Populated for chunked files; null/empty means a single container.</summary>
    public List<FileChunk>? Chunks { get; set; }
}

public sealed class Change
{
    public string Path { get; set; } = string.Empty;
    public ChangeKind Kind { get; set; }
    public FileEntry? Entry { get; set; }
}

/// <summary>An immutable, encrypted commit stored at every replica.</summary>
public sealed class Commit
{
    public string Id { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public List<Change> Changes { get; set; } = [];
}
