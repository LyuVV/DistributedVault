using DistributedVault.Core;
using DistributedVault.Engine;
using DistributedVault.Providers.InMemory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DistributedVault.UnitTests;

internal sealed class VaultFixture : IAsyncDisposable
{
    private readonly IHost _host;

    private VaultFixture(IHost host, IVault vault, InMemoryStorageProvider[] providers)
    {
        _host = host;
        Vault = vault;
        Providers = providers;
    }

    public IVault Vault { get; }

    public InMemoryStorageProvider[] Providers { get; }

    public static async Task<VaultFixture> CreateAsync(
        string directory,
        int copies = 3,
        string nodeId = "node-a",
        WritePolicy policy = WritePolicy.All,
        InMemoryStorageProvider[]? providers = null,
        Dictionary<string, long>? providerChunkSizes = null)
    {
        Environment.SetEnvironmentVariable(
            "DV_VAULT_KEY", Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray()));

        providers ??= Enumerable.Range(0, copies)
            .Select(i => new InMemoryStorageProvider { Id = $"p{i}" })
            .ToArray();

        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .ConfigureServices(services =>
            {
                services.AddDistributedVault(options =>
                {
                    options.VaultId = "test-vault";
                    options.NodeId = nodeId;
                    options.StatePath = Path.Combine(directory, "state.json");
                    options.PendingWritesPath = Path.Combine(directory, "pending.json");
                    options.StagingPath = Path.Combine(directory, "staging");
                    options.Copies = copies;
                    options.WritePolicy = policy;
                    options.SyncInterval = TimeSpan.FromHours(1);
                    options.RepairInterval = TimeSpan.FromHours(1);
                    options.Providers = providers.Select(p =>
                    {
                        var definition = new ProviderDefinition { Id = p.Id };
                        if (providerChunkSizes is not null &&
                            providerChunkSizes.TryGetValue(p.Id, out var chunkSize))
                            definition.Settings["MaxChunkSize"] = chunkSize.ToString();
                        return definition;
                    }).ToList();
                });
                foreach (var provider in providers)
                    services.AddSingleton<IStorageProvider>(provider);
            })
            .Build();

        await host.StartAsync();
        return new VaultFixture(host, host.Services.GetRequiredService<IVault>(), providers);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }
}

internal static class TestDirectory
{
    public static string Create()
    {
        var path = Path.Combine(Path.GetTempPath(), "dv-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(path);
        return path;
    }
}
