using DistributedVault.Core;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class VaultStateTests
{
    [Fact]
    public void ConcurrentWritesConvergeRegardlessOfCommitOrder()
    {
        var older = new CommitId(1, "node-a").ToKeyPart();
        var newer = new CommitId(1, "node-b").ToKeyPart();

        var first = new VaultState();
        first.Apply(Commit("docs/note.txt", older, "old"));
        first.Apply(Commit("docs/note.txt", newer, "new"));

        var second = new VaultState();
        second.Apply(Commit("docs/note.txt", newer, "new"));
        second.Apply(Commit("docs/note.txt", older, "old"));

        Assert.Equal("new", first.Get("docs/note.txt")!.PlainSha256);
        Assert.Equal("new", second.Get("docs/note.txt")!.PlainSha256);
        Assert.Equal(newer, first.Watermark);
    }

    [Fact]
    public void TombstoneWinsAgainstAnOlderWrite()
    {
        var older = new CommitId(5, "node-a").ToKeyPart();
        var newer = new CommitId(6, "node-a").ToKeyPart();

        var state = new VaultState();
        state.Apply(Commit("old.txt", older, "content"));
        state.Apply(new Commit
        {
            Id = newer,
            Changes = [new Change { Path = "old.txt", Kind = ChangeKind.Delete }]
        });
        state.Apply(Commit("old.txt", older, "content"));

        Assert.Null(state.Get("old.txt"));
        Assert.Empty(state.List());
    }

    private static Commit Commit(string path, string version, string hash) => new()
    {
        Id = version,
        Changes =
        [
            new Change
            {
                Path = path,
                Kind = ChangeKind.Upsert,
                Entry = new FileEntry { Version = version, ContainerHash = hash, PlainSha256 = hash }
            }
        ]
    };
}
