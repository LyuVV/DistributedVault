using System.Net;
using System.Text;
using DistributedVault.Core;
using DistributedVault.Providers.GitHub;
using DistributedVault.Providers.GoogleDrive;
using DistributedVault.Providers.Yandex;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class AuthRetryTests
{
    [Fact]
    public async Task GoogleDriveRetriesOnceAfterUnauthorized()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.Unauthorized, "{}"),
            Json(HttpStatusCode.OK, "{\"files\":[]}"));
        using var http = new HttpClient(handler);
        var tokens = new SwitchingTokenProvider();
        var provider = new GoogleDriveStorageProvider(http, tokens);

        Assert.False(await provider.ExistsAsync(ObjectKey.From("v1/vault/data/key")));

        Assert.Equal(2, handler.ResponseCalls);
        Assert.Equal("Bearer old-token", handler.Authorizations[0]);
        Assert.Equal("Bearer new-token", handler.Authorizations[1]);
        Assert.Equal(1, tokens.InvalidateCalls);
    }

    [Fact]
    public async Task GoogleDriveRetriesUploadAfterUnauthorized()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.OK, "{\"files\":[]}"),
            Json(HttpStatusCode.Unauthorized, "{}"),
            Json(HttpStatusCode.OK, "{\"id\":\"file-id\"}"));
        using var http = new HttpClient(handler);
        var tokens = new SwitchingTokenProvider();
        var provider = new GoogleDriveStorageProvider(http, tokens);
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes("payload"));

        await provider.PutAsync(ObjectKey.From("v1/vault/data/key"), content);

        Assert.Equal(3, handler.ResponseCalls);
        Assert.Equal("Bearer old-token", handler.Authorizations[0]);
        Assert.Equal("Bearer old-token", handler.Authorizations[1]);
        Assert.Equal("Bearer new-token", handler.Authorizations[2]);
        Assert.Equal(1, tokens.InvalidateCalls);
        Assert.True(content.CanRead);
    }

    [Fact]
    public async Task GoogleDriveDoesNotRetryMoreThanOnce()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.Unauthorized, "{\"error\":\"invalid_token\"}"),
            Json(HttpStatusCode.Unauthorized, "{\"error\":\"invalid_token\"}"));
        using var http = new HttpClient(handler);
        var provider = new GoogleDriveStorageProvider(http, new SwitchingTokenProvider());

        var exception = await Assert.ThrowsAsync<HttpRequestException>(
            () => provider.ExistsAsync(ObjectKey.From("v1/vault/data/key")));
        Assert.Equal(2, handler.ResponseCalls);
        Assert.Contains("401", exception.Message);
        Assert.Contains("invalid_token", exception.Message);
    }

    [Fact]
    public async Task YandexRetriesOnceAfterUnauthorized()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.Unauthorized, "{}"),
            Json(HttpStatusCode.OK, "{\"name\":\"key\",\"type\":\"file\"}"));
        using var http = new HttpClient(handler);
        var tokens = new SwitchingTokenProvider();
        var provider = new YandexDiskStorageProvider(http, new FakeSettings(), tokens);

        Assert.True(await provider.ExistsAsync(ObjectKey.From("v1/vault/data/key")));

        Assert.Equal(2, handler.ResponseCalls);
        Assert.Equal("OAuth old-token", handler.Authorizations[0]);
        Assert.Equal("OAuth new-token", handler.Authorizations[1]);
        Assert.Equal(1, tokens.InvalidateCalls);
    }

    [Fact]
    public async Task GitHubRetriesOnceAfterUnauthorized()
    {
        var handler = new QueueHandler(
            Json(HttpStatusCode.Unauthorized, "{}"),
            Json(HttpStatusCode.OK, "{\"sha\":\"abc\",\"name\":\"key\"}"));
        using var http = new HttpClient(handler);
        var tokens = new SwitchingTokenProvider();
        var provider = new GitHubStorageProvider(http, new FakeSettings(), tokens);

        Assert.True(await provider.ExistsAsync(ObjectKey.From("v1/vault/data/key")));

        Assert.Equal(2, handler.ResponseCalls);
        Assert.Equal("Bearer old-token", handler.Authorizations[0]);
        Assert.Equal("Bearer new-token", handler.Authorizations[1]);
        Assert.Equal(1, tokens.InvalidateCalls);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };

    private sealed class SwitchingTokenProvider : ITokenProvider
    {
        private string _token = "old-token";

        public int InvalidateCalls { get; private set; }

        public ValueTask<string?> GetAccessTokenAsync(
            string providerId, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>(_token);

        public ValueTask InvalidateAsync(string providerId, CancellationToken ct = default)
        {
            InvalidateCalls++;
            _token = "new-token";
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeSettings : IProviderSettings
    {
        public string GetRoot(string providerId) => "vault";

        public string? GetToken(string providerId) => null;

        public string? GetSetting(string providerId, string name) => name switch
        {
            "Owner" => "owner",
            "Repo" => "repo",
            "Branch" => "main",
            _ => null
        };
    }

    private sealed class QueueHandler : HttpMessageHandler
    {
        private readonly Queue<HttpResponseMessage> _responses;

        public QueueHandler(params HttpResponseMessage[] responses) =>
            _responses = new Queue<HttpResponseMessage>(responses);

        public int ResponseCalls { get; private set; }
        public List<string?> Authorizations { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            ResponseCalls++;
            Authorizations.Add(request.Headers.Authorization?.ToString());
            if (_responses.Count == 0)
                throw new InvalidOperationException("No queued response.");
            return Task.FromResult(_responses.Dequeue());
        }
    }
}
