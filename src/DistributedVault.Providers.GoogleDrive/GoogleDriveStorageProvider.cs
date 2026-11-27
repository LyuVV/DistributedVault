using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DistributedVault.Core;

namespace DistributedVault.Providers.GoogleDrive;

/// <summary>
/// Google Drive provider. Objects are stored as flat files with opaque names, so no folder
/// structure or file names leak to the provider.
/// </summary>
public sealed class GoogleDriveStorageProvider : IStorageProvider
{
    private const string Api = "https://www.googleapis.com/drive/v3";
    private const string UploadApi = "https://www.googleapis.com/upload/drive/v3";
    private readonly HttpClient _http;
    private readonly IProviderSettings _settings;

    public GoogleDriveStorageProvider(HttpClient httpClient, IProviderSettings settings)
    {
        _http = httpClient;
        _settings = settings;
    }

    public string Id => "gdrive";

    public ProviderCapabilities Capabilities { get; } = new(5L * 1024 * 1024 * 1024);

    public async Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default)
    {
        var name = NameOf(key);
        if (await FindIdAsync(name, ct) is { } existing)
            await DeleteByIdAsync(existing, ct);

        using var multipart = new MultipartContent("related");
        var metadata = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { name })));
        metadata.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        multipart.Add(metadata);

        var media = new StreamContent(content);
        media.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        multipart.Add(media);

        using var request = CreateRequest(HttpMethod.Post, $"{UploadApi}/files?uploadType=multipart&fields=id");
        request.Content = multipart;
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    public async Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default)
    {
        var id = await FindIdAsync(NameOf(key), ct)
                 ?? throw new FileNotFoundException("Object not found in Google Drive.", key.Value);

        using var request = CreateRequest(HttpMethod.Get, $"{Api}/files/{Uri.EscapeDataString(id)}?alt=media");
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(destination, ct);
    }

    public async Task DeleteAsync(ObjectKey key, CancellationToken ct = default)
    {
        if (await FindIdAsync(NameOf(key), ct) is { } id)
            await DeleteByIdAsync(id, ct);
    }

    public async IAsyncEnumerable<StoredObjectInfo> ListAsync(
        ObjectPrefix prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var vault = VaultSegment(prefix.Value);
        var namePrefix = $"dv~{Base64Url.Encode(vault)}~";
        string? pageToken = null;
        do
        {
            var query = $"name startsWith '{namePrefix}' and trashed = false";
            var url = $"{Api}/files?q={Uri.EscapeDataString(query)}" +
                      "&fields=nextPageToken,files(id,name,size,modifiedTime)&pageSize=1000";
            if (!string.IsNullOrEmpty(pageToken))
                url += "&pageToken=" + Uri.EscapeDataString(pageToken);

            using var request = CreateRequest(HttpMethod.Get, url);
            using var response = await _http.SendAsync(request, ct);
            response.EnsureSuccessStatusCode();
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));

            if (document.RootElement.TryGetProperty("files", out var files))
            {
                foreach (var file in files.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var name = file.GetProperty("name").GetString() ?? string.Empty;
                    if (!TryKeyOf(name, out var key))
                        continue;
                    if (!key.Value.StartsWith(prefix.Value, StringComparison.Ordinal))
                        continue;

                    long? size = file.TryGetProperty("size", out var sizeNode) &&
                                 long.TryParse(sizeNode.GetString(), out var parsedSize)
                        ? parsedSize
                        : null;
                    DateTimeOffset? modified = file.TryGetProperty("modifiedTime", out var dateNode) &&
                                               DateTimeOffset.TryParse(dateNode.GetString(), out var parsedDate)
                        ? parsedDate
                        : null;
                    yield return new StoredObjectInfo(key, size, modified);
                }
            }

            pageToken = document.RootElement.TryGetProperty("nextPageToken", out var token)
                ? token.GetString()
                : null;
        } while (pageToken is not null);
    }

    public async Task<bool> ExistsAsync(ObjectKey key, CancellationToken ct = default) =>
        await FindIdAsync(NameOf(key), ct) is not null;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<string?> FindIdAsync(string name, CancellationToken ct)
    {
        var query = $"name = '{name}' and trashed = false";
        var url = $"{Api}/files?q={Uri.EscapeDataString(query)}&fields=files(id)&pageSize=1";
        using var request = CreateRequest(HttpMethod.Get, url);
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!document.RootElement.TryGetProperty("files", out var files) || files.GetArrayLength() == 0)
            return null;
        return files[0].GetProperty("id").GetString();
    }

    private async Task DeleteByIdAsync(string id, CancellationToken ct)
    {
        using var request = CreateRequest(HttpMethod.Delete, $"{Api}/files/{Uri.EscapeDataString(id)}");
        using var response = await _http.SendAsync(request, ct);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        var token = _settings.GetToken(Id);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }

    private static string VaultSegment(string prefix)
    {
        var parts = prefix.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 1 ? parts[1] : parts.Length > 0 ? parts[0] : "vault";
    }

    private static string NameOf(ObjectKey key)
    {
        var vault = VaultSegment(key.Value);
        return $"dv~{Base64Url.Encode(vault)}~{Base64Url.Encode(key.Value)}";
    }

    private static bool TryKeyOf(string name, out ObjectKey key)
    {
        key = default;
        var parts = name.Split('~');
        if (parts.Length != 3 || parts[0] != "dv")
            return false;
        try
        {
            key = ObjectKey.From(Base64Url.Decode(parts[2]));
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
