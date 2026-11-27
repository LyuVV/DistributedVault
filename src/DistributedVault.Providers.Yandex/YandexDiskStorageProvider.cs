using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text.Json;
using DistributedVault.Core;

namespace DistributedVault.Providers.Yandex;

public sealed class YandexDiskStorageProvider : IStorageProvider
{
    private const string Api = "https://cloud-api.yandex.net/v1/disk";
    private readonly HttpClient _http;
    private readonly IProviderSettings _settings;

    public YandexDiskStorageProvider(HttpClient httpClient, IProviderSettings settings)
    {
        _http = httpClient;
        _settings = settings;
    }

    public string Id => "yandex";

    public ProviderCapabilities Capabilities { get; } = new(10L * 1024 * 1024 * 1024);

    public async Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default)
    {
        var href = await GetLinkAsync("upload", key, "overwrite=true", ct);
        using var request = new HttpRequestMessage(HttpMethod.Put, href);
        request.Headers.ExpectContinue = false;
        using var body = new StreamContent(content);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        request.Content = body;
        await EnsureSuccessAsync(request, ct);
    }

    public async Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default)
    {
        var href = await GetLinkAsync("download", key, query: null, ct);
        using var request = new HttpRequestMessage(HttpMethod.Get, href);
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(destination, ct);
    }

    public async Task DeleteAsync(ObjectKey key, CancellationToken ct = default)
    {
        var url = $"{Api}/resources?path={Encode(BuildPath(key))}";
        using var request = CreateRequest(HttpMethod.Delete, url);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode != System.Net.HttpStatusCode.NotFound)
            response.EnsureSuccessStatusCode();
    }

    public async IAsyncEnumerable<StoredObjectInfo> ListAsync(
        ObjectPrefix prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var parts = prefix.Value.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folderParts = parts.Length > 0 ? parts[..^1] : [];
        var keyPrefix = folderParts.Length > 0 ? string.Join('/', folderParts) + "/" : string.Empty;
        var yandexFolder = CombineRoot(folderParts);

        await foreach (var item in ListFolderAsync(yandexFolder, keyPrefix, prefix.Value, ct))
            yield return item;
    }

    public async Task<bool> ExistsAsync(ObjectKey key, CancellationToken ct = default)
    {
        var url = $"{Api}/resources?path={Encode(BuildPath(key))}";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
            return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<string> GetLinkAsync(string action, ObjectKey key, string? query, CancellationToken ct)
    {
        var url = $"{Api}/resources/{action}?path={Encode(BuildPath(key))}";
        if (!string.IsNullOrEmpty(query))
            url += "&" + query;

        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return document.RootElement.GetProperty("href").GetString()
               ?? throw new InvalidDataException("Yandex.Disk did not return an href.");
    }

    private async IAsyncEnumerable<StoredObjectInfo> ListFolderAsync(
        string folder,
        string keyPrefix,
        string filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var offset = 0;
        while (true)
        {
            var url = $"{Api}/resources?path={Encode(folder)}&limit=1000&offset={offset}";
            using var request = CreateRequest(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, ct);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                yield break;
            response.EnsureSuccessStatusCode();

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var root = document.RootElement;
            if (!root.TryGetProperty("_embedded", out var embedded) ||
                !embedded.TryGetProperty("items", out var items))
                yield break;

            var count = 0;
            foreach (var item in items.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                count++;
                var name = item.GetProperty("name").GetString() ?? string.Empty;
                var type = item.GetProperty("type").GetString();
                if (type == "dir")
                {
                    await foreach (var nested in ListFolderAsync(
                                       folder + "/" + name, keyPrefix + name + "/", filter, ct))
                        yield return nested;
                    continue;
                }

                var key = ObjectKey.From(keyPrefix + name);
                if (!key.Value.StartsWith(filter, StringComparison.Ordinal))
                    continue;

                long? size = item.TryGetProperty("size", out var sizeNode) ? sizeNode.GetInt64() : null;
                DateTimeOffset? modified = item.TryGetProperty("modified", out var dateNode) &&
                                           DateTimeOffset.TryParse(dateNode.GetString(), out var parsed)
                    ? parsed
                    : null;
                yield return new StoredObjectInfo(key, size, modified);
            }

            if (count < 1000)
                yield break;
            offset += count;
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        var token = _settings.GetToken(Id);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.TryAddWithoutValidation("Authorization", $"OAuth {token}");
        return request;
    }

    private async Task EnsureSuccessAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    private string BuildPath(ObjectKey key) => CombineRoot(key.Value.Split('/', StringSplitOptions.RemoveEmptyEntries));

    private string CombineRoot(IReadOnlyList<string> parts)
    {
        var root = _settings.GetRoot(Id).Trim('/');
        var joined = string.Join('/', parts);
        return root.Length > 0 ? root + "/" + joined : joined;
    }

    private static string Encode(string value) => Uri.EscapeDataString(value);
}
