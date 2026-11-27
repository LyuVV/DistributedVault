using System.CommandLine;
using System.CommandLine.Builder;
using System.CommandLine.Parsing;
using DistributedVault.Core;
using DistributedVault.Engine;
using DistributedVault.Providers.GitHub;
using DistributedVault.Providers.LocalFileSystem;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

if (args.Length > 0 && string.Equals(args[0], "keygen", StringComparison.OrdinalIgnoreCase))
{
    Console.WriteLine(Convert.ToBase64String(
        System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
    return 0;
}

var configuration = new ConfigurationBuilder()
    .SetBasePath(AppContext.BaseDirectory)
    .AddJsonFile("appsettings.json", optional: true)
    .AddEnvironmentVariables()
    .Build();

if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DV_VAULT_PASSPHRASE")) &&
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DV_VAULT_KEY")))
{
    Console.Error.WriteLine("Set DV_VAULT_PASSPHRASE and DV_VAULT_SALT, or generate a key with 'DistributedVault.Cli.exe keygen' and set DV_VAULT_KEY.");
    return 2;
}

var keyFromEnvironment = Environment.GetEnvironmentVariable("DV_VAULT_KEY");
if (!string.IsNullOrWhiteSpace(keyFromEnvironment))
{
    try
    {
        if (Convert.FromBase64String(keyFromEnvironment.Trim()).Length != 32)
            throw new FormatException();
    }
    catch (FormatException)
    {
        Console.Error.WriteLine("DV_VAULT_KEY must be base64-encoded 32 bytes. Generate one with 'DistributedVault.Cli.exe keygen'.");
        return 2;
    }
}

var saltFromEnvironment = Environment.GetEnvironmentVariable("DV_VAULT_SALT");
if (!string.IsNullOrWhiteSpace(saltFromEnvironment))
{
    try
    {
        _ = Convert.FromBase64String(saltFromEnvironment.Trim());
    }
    catch (FormatException)
    {
        Console.Error.WriteLine("DV_VAULT_SALT must be base64-encoded random bytes (for example: openssl rand -base64 16).");
        return 2;
    }
}

var host = Host.CreateDefaultBuilder()
    .ConfigureLogging(logging => logging.SetMinimumLevel(LogLevel.Warning))
    .ConfigureServices(services =>
    {
        services.AddSingleton<IConfiguration>(configuration);
        services.AddDistributedVault(configuration);
        services.AddDistributedVaultProvider<LocalFileSystemStorageProvider>();

        // The GitHub provider is activated only when Owner and Repo are configured,
        // so a partially filled config cannot break existing vaults.
        var githubConfigured = configuration.GetSection("Vault:Providers").GetChildren()
            .Any(p => string.Equals(p["Id"], "github", StringComparison.OrdinalIgnoreCase)
                      && !string.IsNullOrWhiteSpace(p["Settings:Owner"])
                      && !string.IsNullOrWhiteSpace(p["Settings:Repo"]));
        if (githubConfigured)
            services.AddDistributedVaultProvider<GitHubStorageProvider>();
    })
    .Build();

try
{
    await host.StartAsync();
}
catch (Exception ex) when (ex is InvalidOperationException or FormatException or ArgumentException)
{
    Console.Error.WriteLine($"Configuration error: {ex.Message}");
    return 2;
}

var vault = host.Services.GetRequiredService<IVault>();

var root = new RootCommand("DistributedVault sample CLI. Vault paths are logical and relative, e.g. docs/note.txt");

var sourceArgument = new Argument<string>("source", "Local file to upload");

var writePathOption = CreatePathOption();
var writeFlushOption = CreateFlushOption();
var writeCommand = new Command("write", "Write a local file into the vault")
{
    sourceArgument, writePathOption, writeFlushOption
};
writeCommand.SetHandler(async (string source, string path, int flushSeconds) =>
{
    await using var stream = File.OpenRead(source);
    await vault.WriteFileAsync(path, stream);
    await vault.FlushAsync(TimeSpan.FromSeconds(flushSeconds));
    Console.WriteLine($"Stored {path}");
    var status = await vault.GetStatusAsync();
    if (status.PendingWrites > 0)
        Console.Error.WriteLine($"Warning: {status.PendingWrites} write(s) still pending. Run 'retry' after fixing the provider.");
}, sourceArgument, writePathOption, writeFlushOption);

var readPathOption = CreatePathOption();
var readOutOption = CreateOutOption();
var readCommand = new Command("read", "Read a vault file to a local path") { readPathOption, readOutOption };
readCommand.SetHandler(async (string path, string destination) =>
{
    await using var stream = await vault.OpenReadAsync(path);
    await using var output = File.Create(destination);
    await stream.CopyToAsync(output);
    Console.WriteLine($"Restored {path} -> {destination}");
}, readPathOption, readOutOption);

var prefixOption = new Option<string>("--prefix", () => string.Empty, "Vault path prefix to list");
var listCommand = new Command("list", "List vault entries") { prefixOption };
listCommand.SetHandler(async (string prefix) =>
{
    await foreach (var entry in vault.ListAsync(prefix))
        Console.WriteLine($"{(entry.IsDirectory ? "dir " : "file")} {entry.Path} ({entry.Size} bytes)");
}, prefixOption);

var deletePathOption = CreatePathOption();
var deleteFlushOption = CreateFlushOption();
var deleteCommand = new Command("delete", "Delete a vault file") { deletePathOption, deleteFlushOption };
deleteCommand.SetHandler(async (string path, int flushSeconds) =>
{
    await vault.DeleteAsync(path);
    await vault.FlushAsync(TimeSpan.FromSeconds(flushSeconds));
    Console.WriteLine($"Deleted {path}");
    var status = await vault.GetStatusAsync();
    if (status.PendingWrites > 0)
        Console.Error.WriteLine($"Warning: {status.PendingWrites} write(s) still pending. Run 'retry' after fixing the provider.");
}, deletePathOption, deleteFlushOption);

var syncCommand = new Command("sync", "Synchronize with remote commits");
syncCommand.SetHandler(async () =>
{
    await vault.SyncAsync();
    Console.WriteLine("Synchronized");
});

var retryCommand = new Command("retry", "Retry replication records that were deferred after repeated failures");
retryCommand.SetHandler(async () =>
{
    await vault.RetryPendingAsync();
    await vault.FlushAsync();
    Console.WriteLine("Retry finished");
});

var repairCommand = new Command("repair", "Verify and repair replicas");
repairCommand.SetHandler(async () =>
{
    await vault.RepairAsync();
    Console.WriteLine("Repair finished");
});

var statusCommand = new Command("status", "Show vault status");
statusCommand.SetHandler(async () =>
{
    var status = await vault.GetStatusAsync();
    Console.WriteLine($"Watermark: {status.Watermark}");
    Console.WriteLine($"Entries: {status.EntryCount}");
    Console.WriteLine($"Pending writes: {status.PendingWrites}");
    Console.WriteLine($"Healthy providers: {status.HealthyProviders}");
    foreach (var issue in status.RecentIssues)
        Console.WriteLine($"Issue: {issue.Code} - {issue.Message}");
});

var keygenCommand = new Command("keygen", "Generate a base64-encoded 32-byte master key");
keygenCommand.SetHandler(() => Console.WriteLine(Convert.ToBase64String(
    System.Security.Cryptography.RandomNumberGenerator.GetBytes(32))));

root.AddCommand(keygenCommand);
root.AddCommand(writeCommand);
root.AddCommand(readCommand);
root.AddCommand(listCommand);
root.AddCommand(deleteCommand);
root.AddCommand(syncCommand);
root.AddCommand(retryCommand);
root.AddCommand(repairCommand);
root.AddCommand(statusCommand);

var parser = new CommandLineBuilder(root)
    .UseExceptionHandler((exception, context) =>
    {
        Console.Error.WriteLine(exception.Message);
        context.ExitCode = 2;
    })
    .Build();

var result = await parser.InvokeAsync(args);
await host.StopAsync();
return result;

static Option<string> CreatePathOption() =>
    new(["--path", "-p"], "Logical path inside the vault, e.g. docs/note.txt")
    {
        IsRequired = true
    };

static Option<int> CreateFlushOption() =>
    new("--flush-timeout", () => 120, "Seconds to wait for background replication before exiting");

static Option<string> CreateOutOption() =>
    new(["--out", "-o"], "Local destination file")
    {
        IsRequired = true
    };
