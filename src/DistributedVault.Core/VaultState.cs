namespace DistributedVault.Core;

/// <summary>
/// Deterministic fold of all commits. Tombstones are kept forever in phase 1.
/// </summary>
public sealed class VaultState
{
    private readonly Dictionary<string, FileEntry> _entries = new(StringComparer.Ordinal);
    private readonly HashSet<string> _knownCommits = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, FileEntry> Entries => _entries;

    public IReadOnlyCollection<string> KnownCommits => _knownCommits;

    public string Watermark { get; private set; } = string.Empty;

    public void Restore(
        IEnumerable<KeyValuePair<string, FileEntry>> entries,
        IEnumerable<string> knownCommits,
        string watermark)
    {
        _entries.Clear();
        foreach (var pair in entries)
            _entries[pair.Key] = pair.Value;
        _knownCommits.Clear();
        foreach (var id in knownCommits)
            _knownCommits.Add(id);
        Watermark = watermark;
    }

    public void Apply(Commit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);

        foreach (var change in commit.Changes)
        {
            if (string.IsNullOrWhiteSpace(change.Path))
                continue;

            var path = VaultPath.Normalize(change.Path);
            var incomingVersion = change.Entry?.Version ?? commit.Id;

            if (_entries.TryGetValue(path, out var current) &&
                Compare(current.Version, incomingVersion) >= 0)
                continue;

            _entries[path] = change.Kind == ChangeKind.Delete
                ? new FileEntry { Version = incomingVersion, IsDeleted = true }
                : change.Entry ?? new FileEntry { Version = incomingVersion };
        }

        _knownCommits.Add(commit.Id);
        if (Compare(commit.Id, Watermark) > 0)
            Watermark = commit.Id;
    }

    public FileEntry? Get(string path) =>
        _entries.TryGetValue(VaultPath.Normalize(path), out var entry) && !entry.IsDeleted
            ? entry
            : null;

    public IEnumerable<KeyValuePair<string, FileEntry>> List(string prefix = "")
    {
        var normalized = string.IsNullOrWhiteSpace(prefix) ? string.Empty : VaultPath.Normalize(prefix);
        return _entries
            .Where(pair => !pair.Value.IsDeleted && VaultPath.IsUnder(pair.Key, normalized))
            .OrderBy(pair => pair.Key, StringComparer.Ordinal);
    }

    private static int Compare(string left, string right) => CommitId.Compare(left, right);
}
