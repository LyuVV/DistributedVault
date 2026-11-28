using System.Net.Http;
using System.Text;
using DistributedVault.Core;
using DistributedVault.Engine;
using DistributedVault.Providers.InMemory;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class VaultIntegrationTests
{
    [Fact]
    public async Task WriteReplicatesEncryptedDataToEveryProviderAndReadsBack()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(directory, copies: 3);
        var payload = Encoding.UTF8.GetBytes("top-secret-payload-42");

        await using (var source = new MemoryStream(payload))
            await fixture.Vault.WriteFileAsync("docs/note.txt", source);

        await using var restored = await fixture.Vault.OpenReadAsync("docs/note.txt");
        using var buffer = new MemoryStream();
        await restored.CopyToAsync(buffer);
        Assert.Equal(payload, buffer.ToArray());

        var prefix = ObjectPrefix.From("v1/test-vault/data/");
        foreach (var provider in fixture.Providers)
        {
            var objects = new List<StoredObjectInfo>();
            await foreach (var item in provider.ListAsync(prefix))
                objects.Add(item);
            Assert.Single(objects);

            using var stored = new MemoryStream();
            await provider.GetAsync(objects[0].Key, stored);
            Assert.True(stored.ToArray().AsSpan().IndexOf(payload) < 0);
        }
    }

    [Fact]
    public async Task LargeFileIsSplitUsingTheSmallestProviderChunkSize()
    {
        var directory = TestDirectory.Create();
        var chunkSizes = new Dictionary<string, long>
        {
            ["p0"] = 64L * 1024,
            ["p1"] = 128L * 1024,
            ["p2"] = 256L * 1024
        };
        await using var fixture = await VaultFixture.CreateAsync(
            directory, copies: 3, providerChunkSizes: chunkSizes);

        var payload = new byte[200 * 1024];
        Random.Shared.NextBytes(payload);
        await using (var source = new MemoryStream(payload))
            await fixture.Vault.WriteFileAsync("large.bin", source);

        await using var restored = await fixture.Vault.OpenReadAsync("large.bin");
        using var buffer = new MemoryStream();
        await restored.CopyToAsync(buffer);
        Assert.Equal(payload, buffer.ToArray());

        var prefix = ObjectPrefix.From("v1/test-vault/data/");
        foreach (var provider in fixture.Providers)
        {
            var count = 0;
            await foreach (var _ in provider.ListAsync(prefix))
                count++;
            Assert.Equal(4, count);
        }
    }

    [Fact]
    public async Task SmallFileStillUsesOneContainer()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(directory, copies: 3);

        await using var source = new MemoryStream("tiny"u8.ToArray());
        await fixture.Vault.WriteFileAsync("tiny.txt", source);

        var prefix = ObjectPrefix.From("v1/test-vault/data/");
        foreach (var provider in fixture.Providers)
        {
            var count = 0;
            await foreach (var _ in provider.ListAsync(prefix))
                count++;
            Assert.Equal(1, count);
        }
    }

    [Fact]
    public async Task FlushDrainsPendingAsyncWrites()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(
            directory, copies: 3, policy: WritePolicy.Async);

        await using (var source = new MemoryStream("flush me"u8.ToArray()))
            await fixture.Vault.WriteFileAsync("flush.txt", source);

        Assert.True((await fixture.Vault.GetStatusAsync()).PendingWrites > 0);

        await fixture.Vault.FlushAsync();

        Assert.Equal(0, (await fixture.Vault.GetStatusAsync()).PendingWrites);
        Assert.All(fixture.Providers, p => Assert.True(p.Count >= 2));
    }

    [Fact]
    public async Task AsyncWriteEventuallyReplicates()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(
            directory, copies: 3, policy: WritePolicy.Async);

        var payload = Encoding.UTF8.GetBytes("async payload");
        await using (var source = new MemoryStream(payload))
            await fixture.Vault.WriteFileAsync("async.txt", source);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (fixture.Providers.Any(p => p.Count < 2) && DateTime.UtcNow < deadline)
            await Task.Delay(100);

        Assert.All(fixture.Providers, p => Assert.True(p.Count >= 2));
        await using var restored = await fixture.Vault.OpenReadAsync("async.txt");
        using var buffer = new MemoryStream();
        await restored.CopyToAsync(buffer);
        Assert.Equal(payload, buffer.ToArray());
    }

    [Fact]
    public async Task ReadIgnoresFailedAndCorruptedReplicas()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(directory, copies: 3);
        var payload = Encoding.UTF8.GetBytes("resilient payload");
        await using (var source = new MemoryStream(payload))
            await fixture.Vault.WriteFileAsync("resilient.txt", source);

        fixture.Providers[0].GetFailureHook = _ => new HttpRequestException("offline");
        fixture.Providers[1].GetFailureHook = _ => new InvalidDataException("corrupt");

        await using var restored = await fixture.Vault.OpenReadAsync("resilient.txt");
        using var buffer = new MemoryStream();
        await restored.CopyToAsync(buffer);
        Assert.Equal(payload, buffer.ToArray());
    }

    [Fact]
    public async Task RepairRestoresAMissingReplica()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(directory, copies: 3);
        await using (var source = new MemoryStream("repair me"u8.ToArray()))
            await fixture.Vault.WriteFileAsync("repair.txt", source);

        var prefix = ObjectPrefix.From("v1/test-vault/data/");
        var keys = new List<ObjectKey>();
        await foreach (var item in fixture.Providers[0].ListAsync(prefix))
            keys.Add(item.Key);
        Assert.Single(keys);

        await fixture.Providers[1].DeleteAsync(keys[0]);
        Assert.False(await fixture.Providers[1].ExistsAsync(keys[0]));

        await fixture.Vault.RepairAsync();
        Assert.True(await fixture.Providers[1].ExistsAsync(keys[0]));
    }

    [Fact]
    public async Task WritingTwoDifferentPathsKeepsTwoDistinctFiles()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(directory, copies: 3);

        await using (var first = new MemoryStream("first"u8.ToArray()))
            await fixture.Vault.WriteFileAsync("docs/11.pdf", first);
        await using (var second = new MemoryStream("second"u8.ToArray()))
            await fixture.Vault.WriteFileAsync("docs/22.txt", second);

        var paths = new List<string>();
        await foreach (var entry in fixture.Vault.ListAsync())
            paths.Add(entry.Path);
        Assert.Equal(new[] { "docs/11.pdf", "docs/22.txt" }, paths);

        Assert.Equal("first", await ReadAllAsync(fixture.Vault, "docs/11.pdf"));
        Assert.Equal("second", await ReadAllAsync(fixture.Vault, "docs/22.txt"));
    }

    private static async Task<string> ReadAllAsync(IVault vault, string path)
    {
        await using var stream = await vault.OpenReadAsync(path);
        using var buffer = new StreamReader(stream);
        return await buffer.ReadToEndAsync();
    }

    [Fact]
    public async Task SecondNodeSynchronizesCommitsAndReadsTheFile()
    {
        var providers = Enumerable.Range(0, 3)
            .Select(i => new InMemoryStorageProvider { Id = $"shared{i}" })
            .ToArray();

        await using var first = await VaultFixture.CreateAsync(
            TestDirectory.Create(), nodeId: "node-a", providers: providers);
        await using var second = await VaultFixture.CreateAsync(
            TestDirectory.Create(), nodeId: "node-b", providers: providers);

        var payload = Encoding.UTF8.GetBytes("shared across nodes");
        await using (var source = new MemoryStream(payload))
            await first.Vault.WriteFileAsync("shared/note.txt", source);

        await second.Vault.SyncAsync();

        await using var restored = await second.Vault.OpenReadAsync("shared/note.txt");
        using var buffer = new MemoryStream();
        await restored.CopyToAsync(buffer);
        Assert.Equal(payload, buffer.ToArray());
    }

    [Fact]
    public async Task DeleteRemovesTheFileFromTheVirtualTree()
    {
        var directory = TestDirectory.Create();
        await using var fixture = await VaultFixture.CreateAsync(directory, copies: 3);
        await using (var source = new MemoryStream("temporary"u8.ToArray()))
            await fixture.Vault.WriteFileAsync("temporary.txt", source);

        await fixture.Vault.DeleteAsync("temporary.txt");

        var count = 0;
        await foreach (var _ in fixture.Vault.ListAsync())
            count++;
        Assert.Equal(0, count);

        await Assert.ThrowsAsync<FileNotFoundException>(async () =>
        {
            await fixture.Vault.OpenReadAsync("temporary.txt");
        });
    }
}
