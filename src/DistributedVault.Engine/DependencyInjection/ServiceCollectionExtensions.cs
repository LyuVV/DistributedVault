using DistributedVault.Core;
using DistributedVault.Engine.Services;
using DistributedVault.Encryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddDistributedVault(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var vaultSection = configuration.GetSection("Vault");
        services.Configure<VaultOptions>(vaultSection.Exists() ? vaultSection : configuration);

        var encryptionSection = configuration.GetSection("Encryption");
        if (!encryptionSection.Exists())
            encryptionSection = configuration.GetSection("Vault:Encryption");
        services.Configure<EncryptionOptions>(encryptionSection);
        services.Configure<RefreshTokenOptions>(configuration.GetSection("RefreshTokens"));

        return AddCore(services);
    }

    public static IServiceCollection AddDistributedVault(
        this IServiceCollection services,
        Action<VaultOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        services.Configure(configure);
        services.AddOptions<EncryptionOptions>();
        services.AddOptions<RefreshTokenOptions>();
        return AddCore(services);
    }

    public static IServiceCollection AddDistributedVaultProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, IStorageProvider
    {
        services.AddSingleton<IStorageProvider, TProvider>();
        return services;
    }

    private static IServiceCollection AddCore(IServiceCollection services)
    {
        services.AddOptions();
        services.AddHttpClient();
        services.PostConfigure<VaultOptions>(Normalize);

        services.TryAddSingleton<ICredentialStore, EnvironmentCredentialStore>();
        services.TryAddSingleton<ITokenProvider, OAuthTokenProvider>();
        services.TryAddSingleton<IProviderSettings, DefaultProviderSettings>();
        services.TryAddSingleton<ITimeProvider, SystemTimeProvider>();
        services.TryAddSingleton<IEncryptionProvider, EnvelopeEncryptionProvider>();

        services.AddSingleton(new SemaphoreSlim(1, 1));
        services.AddSingleton<VaultState>();
        services.AddSingleton<LamportClock>();
        services.AddSingleton<LocalStateStore>();
        services.AddSingleton<PendingReplicationStore>();
        services.AddSingleton<ProviderHealthTracker>();
        services.AddSingleton<ProviderRegistry>();
        services.AddSingleton<ReplicationPlanner>();
        services.AddSingleton<ChunkSizePolicy>();
        services.AddSingleton<ObjectKeyFactory>();
        services.AddSingleton<RaceReader>();
        services.AddSingleton<ReplicationExecutor>();
        services.AddSingleton<OutboxProcessor>();
        services.AddSingleton<VaultDiagnostics>();
        services.AddSingleton<IVaultDiagnostics>(sp => sp.GetRequiredService<VaultDiagnostics>());
        services.AddSingleton<SyncService>();
        services.AddSingleton<RepairService>();
        services.AddSingleton<ReadService>();
        services.AddSingleton<Vault>();
        services.AddSingleton<IVault>(sp => sp.GetRequiredService<Vault>());
        services.AddSingleton<IHostedService, ReplicationWorker>();

        return services;
    }

    private static void Normalize(VaultOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.VaultId))
            throw new InvalidOperationException("Vault:VaultId is required.");
        options.Copies = Math.Max(1, options.Copies);

        if (!string.IsNullOrWhiteSpace(options.NodeId))
            return;

        var fromEnvironment = Environment.GetEnvironmentVariable("DV_NODE_ID");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            options.NodeId = fromEnvironment;
            return;
        }

        var directory = Path.GetDirectoryName(Path.GetFullPath(options.StatePath))!;
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "node.id");
        options.NodeId = File.Exists(path)
            ? File.ReadAllText(path).Trim()
            : Guid.NewGuid().ToString("N");
        if (!File.Exists(path))
            File.WriteAllText(path, options.NodeId);
    }
}
