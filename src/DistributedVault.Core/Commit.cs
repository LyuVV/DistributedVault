namespace DistributedVault.Core;

public enum ChangeKind
{
    Upsert = 0,
    Delete = 1
}

public sealed class FileEntry
{
    public string ContainerHash { get; set; } = string.Empty;
    public long Size { get; set; }
    public string PlainSha256 { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public bool IsDirectory { get; set; }
    public bool IsDeleted { get; set; }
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
