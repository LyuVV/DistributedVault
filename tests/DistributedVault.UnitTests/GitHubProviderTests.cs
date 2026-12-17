using System.Net;
using System.Text;
using System.Text.Json;
using DistributedVault.Core;
using DistributedVault.Providers.GitHub;
using Xunit;

namespace DistributedVault.UnitTests;

public sealed class GitHubProviderTests
{
    [Fact]
    public async Task PutGetExistsDeleteRoundTrip()
    {
        var handler = new FakeGitHubHandler();
        using var http = new HttpClient(handler);
        var provider = new GitHubStorageProvider(http, new FakeSettings(), new FakeTokenProvider());
        var key = ObjectKey.From("v1/vault/data/abc123");
        var payload = Encoding.UTF8.GetBytes("encrypted-content");

        await using (var source = new MemoryStream(payload))
            await provider.PutAsync(key, source);

        Assert.True(await provider.ExistsAsync(key));

        await using var destination = new MemoryStream();
        await provider.GetAsync(key, destination);
        Assert.Equal(payload, destination.ToArray());

        await provider.DeleteAsync(key);
        Assert.False(await provider.ExistsAsync(key));
    }

    private sealed class FakeTokenProvider : ITokenProvider
    {
        public ValueTask<string?> GetAccessTokenAsync(string providerId, CancellationToken ct = default) =>
            ValueTask.FromResult<string?>("test-token");

        public ValueTask InvalidateAsync(string providerId, CancellationToken ct = default) =>
            ValueTask.CompletedTask;
    }

    private sealed class FakeSettings : IProviderSettings
    {
        public string GetRoot(string providerId) => "vault";

        public string? GetToken(string providerId) => "test-token";

        public string? GetSetting(string providerId, string name) => name switch
        {
            "Owner" => "owner",
            "Repo" => "repo",
            "Branch" => "main",
            _ => null
        };
    }

    private sealed class FakeGitHubHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, byte[]> _files = new(StringComparer.Ordinal);

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            var marker = "/contents/";
            var markerIndex = url.AbsolutePath.IndexOf(marker, StringComparison.Ordinal);
            if (markerIndex < 0)
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            var path = Uri.UnescapeDataString(url.AbsolutePath[(markerIndex + marker.Length)..]);
            var raw = request.Headers.Accept.Any(h => h.MediaType?.Contains("raw") == true);

            if (request.Method == HttpMethod.Put)
            {
                var body = await JsonDocument.ParseAsync(
                    await request.Content!.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                var content = body.RootElement.GetProperty("content").GetString()!;
                _files[path] = Convert.FromBase64String(content);
                return Json(new { content = new { } });
            }

            if (request.Method == HttpMethod.Delete)
            {
                _files.Remove(path);
                return Json(new { });
            }

            if (!_files.TryGetValue(path, out var bytes))
                return new HttpResponseMessage(HttpStatusCode.NotFound);

            if (raw)
            {
                var response = new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(bytes)
                };
                return response;
            }

            return Json(new
            {
                name = path.Split('/').Last(),
                path,
                sha = Convert.ToHexString(bytes),
                size = bytes.Length,
                content = Convert.ToBase64String(bytes)
            });
        }

        private static HttpResponseMessage Json(object value)
        {
            var json = JsonSerializer.Serialize(value);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };
        }
    }
}
