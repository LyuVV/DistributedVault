using DistributedVault.Core;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class VaultPathTests
{
    [Theory]
    [InlineData(@"C:\Temp\folder\file.txt")]
    [InlineData("/var/tmp/file.txt")]
    [InlineData(@"\\server\share\file.txt")]
    [InlineData(@"//server/share/file.txt")]
    [InlineData(@"\rooted\file.txt")]
    public void AbsolutePathsAreRejected(string path) =>
        Assert.Throws<ArgumentException>(() => VaultPath.Normalize(path));

    [Fact]
    public void LogicalPathsAreNormalized()
    {
        Assert.Equal("docs/note.txt", VaultPath.Normalize(@"docs\note.txt"));
        Assert.Equal("docs/note.txt", VaultPath.Normalize("docs/note.txt/"));
    }
}
