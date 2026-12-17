using System.Net;
using System.Text;
using System.Text.Json;
using DistributedVault.Core;
using DistributedVault.Engine;
using DistributedVault.Engine.Services;
using DistributedVault.Providers.GitHub;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class TokenProviderTests
{
    [Fact]
    public async Task RefreshTokenIsCachedUntilInvalidated()
    {
        var handler = new TokenHandler();
        using var http = new HttpClient(handler);
        using var provider = CreateProvider(http, "gdrive");

        Assert.Equal("token-1", await provider.GetAccessTokenAsync("gdrive"));
        Assert.Equal("token-1", await provider.GetAccessTokenAsync("gdrive"));
        Assert.Equal(1, handler.Calls);

        await provider.InvalidateAsync("gdrive");
        handler.NextToken = "token-2";
        Assert.Equal("token-2", await provider.GetAccessTokenAsync("gdrive"));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task CachedTokenIsRefreshedAfterExpiryMargin()
    {
        var handler = new TokenHandler { ExpiresIn = 3600 };
        using var http = new HttpClient(handler);
        var time = new FakeTimeProvider
        {
            UtcNow = new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero)
        };
        using var provider = CreateProvider(http, "gdrive", time);

        Assert.Equal("token-1", await provider.GetAccessTokenAsync("gdrive"));
        time.UtcNow = time.UtcNow.AddSeconds(3539);
        Assert.Equal("token-1", await provider.GetAccessTokenAsync("gdrive"));
        Assert.Equal(1, handler.Calls);

        time.UtcNow = time.UtcNow.AddSeconds(2);
        handler.NextToken = "token-2";
        Assert.Equal("token-2", await provider.GetAccessTokenAsync("gdrive"));
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task StaticTokenIsUsedWhenNoRefreshTokenConfigured()
    {
        var handler = new TokenHandler();
        using var http = new HttpClient(handler);
        var credentials = new DictionaryCredentials(new Dictionary<string, string>
        {
            ["DV_PROVIDER_GITHUB_TOKEN"] = "static-token"
        });
        using var provider = new OAuthTokenProvider(
            http, credentials, Options.Create(new RefreshTokenOptions()), new FakeTimeProvider());

        Assert.Equal("static-token", await provider.GetAccessTokenAsync("github"));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task GitHubFallsBackToEnvironmentToken()
    {
        var oldGithub = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
        var oldGh = Environment.GetEnvironmentVariable("GH_TOKEN");
        try
        {
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", null);
            Environment.SetEnvironmentVariable("GH_TOKEN", "gh-token");
            var handler = new TokenHandler();
            using var http = new HttpClient(handler);
            var credentials = new DictionaryCredentials(new Dictionary<string, string>());
            using var provider = new OAuthTokenProvider(
                http, credentials, Options.Create(new RefreshTokenOptions()), new FakeTimeProvider());

            Assert.Equal("gh-token", await provider.GetAccessTokenAsync("github"));
            Assert.Equal(0, handler.Calls);
        }
        finally
        {
            Environment.SetEnvironmentVariable("GITHUB_TOKEN", oldGithub);
            Environment.SetEnvironmentVariable("GH_TOKEN", oldGh);
        }
    }

    [Fact]
    public async Task ConfiguredTokenEndpointIsUsed()
    {
        var handler = new TokenHandler();
        using var http = new HttpClient(handler);
        var options = new RefreshTokenOptions
        {
            Providers = new Dictionary<string, OAuthProviderOptions>(StringComparer.OrdinalIgnoreCase)
            {
                ["gdrive"] = new() { TokenEndpoint = "https://example.test/token" }
            }
        };
        var credentials = new DictionaryCredentials(new Dictionary<string, string>
        {
            ["DV_PROVIDER_GDRIVE_REFRESH_TOKEN"] = "refresh",
            ["DV_PROVIDER_GDRIVE_CLIENT_ID"] = "client",
            ["DV_PROVIDER_GDRIVE_CLIENT_SECRET"] = "secret"
        });
        using var provider = new OAuthTokenProvider(
            http, credentials, Options.Create(options), new FakeTimeProvider());

        Assert.Equal("token-1", await provider.GetAccessTokenAsync("gdrive"));
        Assert.Equal(new Uri("https://example.test/token"), handler.LastRequestUri);
        Assert.Equal("refresh", handler.LastForm!["refresh_token"]);
        Assert.Equal("client", handler.LastForm["client_id"]);
        Assert.Equal("secret", handler.LastForm["client_secret"]);
    }

    [Fact]
    public async Task RefreshFailureThrowsUsefulError()
    {
        var handler = new TokenHandler
        {
            StatusCode = HttpStatusCode.BadRequest,
            RawBody = "{\"error\":\"invalid_grant\"}"
        };
        using var http = new HttpClient(handler);
        using var provider = CreateProvider(http, "gdrive");

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.GetAccessTokenAsync("gdrive").AsTask());
        Assert.Contains("400", exception.Message);
        Assert.Contains("invalid_grant", exception.Message);
    }

    [Fact]
    public async Task MissingAccessTokenThrowsInvalidDataException()
    {
        var handler = new TokenHandler { RawBody = "{\"token_type\":\"Bearer\"}" };
        using var http = new HttpClient(handler);
        using var provider = CreateProvider(http, "gdrive");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => provider.GetAccessTokenAsync("gdrive").AsTask());
    }

    [Fact]
    public async Task InvalidJsonThrowsInvalidDataException()
    {
        var handler = new TokenHandler { RawBody = "not-json" };
        using var http = new HttpClient(handler);
        using var provider = CreateProvider(http, "gdrive");

        await Assert.ThrowsAsync<InvalidDataException>(
            () => provider.GetAccessTokenAsync("gdrive").AsTask());
    }

    [Fact]
    public async Task UnknownProviderWithoutEndpointThrowsInvalidOperationException()
    {
        var handler = new TokenHandler();
        using var http = new HttpClient(handler);
        var credentials = new DictionaryCredentials(new Dictionary<string, string>
        {
            ["DV_PROVIDER_CUSTOM_REFRESH_TOKEN"] = "refresh"
        });
        using var provider = new OAuthTokenProvider(
            http, credentials, Options.Create(new RefreshTokenOptions()), new FakeTimeProvider());

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => provider.GetAccessTokenAsync("custom").AsTask());
        Assert.Contains("RefreshTokens:Providers:custom:TokenEndpoint", exception.Message);
    }

    [Fact]
    public async Task AddDistributedVaultResolvesTokenProviderFromConfiguration()
    {
        var directory = TestDirectory.Create();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Vault:VaultId"] = "test",
                ["Vault:NodeId"] = "node",
                ["Vault:StatePath"] = Path.Combine(directory, "state.json"),
                ["Vault:Providers:0:Id"] = "github",
                ["Vault:Providers:0:Root"] = "vault",
                ["Vault:Providers:0:Settings:Owner"] = "owner",
                ["Vault:Providers:0:Settings:Repo"] = "repo",
                ["RefreshTokens:Providers:GDrive:TokenEndpoint"] = "https://example.test/gdrive-token"
            })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDistributedVault(configuration);
        services.AddDistributedVaultProvider<GitHubStorageProvider>();
        await using var provider = services.BuildServiceProvider();

        var options = provider.GetRequiredService<IOptions<RefreshTokenOptions>>().Value;
        Assert.Equal("https://example.test/gdrive-token", options.Providers["gdrive"].TokenEndpoint);
        Assert.NotNull(provider.GetRequiredService<ITokenProvider>());
        var storage = Assert.Single(provider.GetRequiredService<IEnumerable<IStorageProvider>>());
        Assert.Equal("github", storage.Id);
    }

    private static OAuthTokenProvider CreateProvider(
        HttpClient http, string providerId, FakeTimeProvider? time = null)
    {
        var credentials = new DictionaryCredentials(new Dictionary<string, string>
        {
            [$"DV_PROVIDER_{providerId.ToUpperInvariant()}_REFRESH_TOKEN"] = "refresh",
            [$"DV_PROVIDER_{providerId.ToUpperInvariant()}_CLIENT_ID"] = "client",
            [$"DV_PROVIDER_{providerId.ToUpperInvariant()}_CLIENT_SECRET"] = "secret"
        });
        return new OAuthTokenProvider(
            http, credentials, Options.Create(new RefreshTokenOptions()), time ?? new FakeTimeProvider());
    }

    private sealed class TokenHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public string NextToken { get; set; } = "token-1";
        public int ExpiresIn { get; set; } = 3600;
        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;
        public string? RawBody { get; set; }
        public Uri? LastRequestUri { get; private set; }
        public Dictionary<string, string>? LastForm { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequestUri = request.RequestUri;
            if (request.Content is not null)
            {
                var content = await request.Content.ReadAsStringAsync(cancellationToken);
                LastForm = content.Split('&', StringSplitOptions.RemoveEmptyEntries)
                    .Select(pair => pair.Split('=', 2))
                    .ToDictionary(
                        parts => Uri.UnescapeDataString(parts[0].Replace('+', ' ')),
                        parts => parts.Length > 1
                            ? Uri.UnescapeDataString(parts[1].Replace('+', ' '))
                            : string.Empty);
            }

            var body = RawBody ?? JsonSerializer.Serialize(
                new { access_token = NextToken, expires_in = ExpiresIn });
            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }

    private sealed class DictionaryCredentials : ICredentialStore
    {
        private readonly Dictionary<string, string> _values;

        public DictionaryCredentials(Dictionary<string, string> values) => _values = values;

        public ValueTask<string?> GetAsync(string name, CancellationToken ct = default) =>
            ValueTask.FromResult(_values.TryGetValue(name, out var value) ? value : null);
    }

    private sealed class FakeTimeProvider : ITimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
    }
}
