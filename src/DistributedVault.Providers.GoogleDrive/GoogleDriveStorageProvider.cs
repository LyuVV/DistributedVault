using System.Net;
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
    private readonly ITokenProvider _tokens;

    public GoogleDriveStorageProvider(HttpClient httpClient, ITokenProvider tokens)
    {
        _http = httpClient;
        _tokens = tokens;
    }

    public string Id => "gdrive";

    public ProviderCapabilities Capabilities { get; } = new(5L * 1024 * 1024 * 1024);

    public async Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default)
    {
        var name = NameOf(key);
        if (await FindIdAsync(name, ct) is { } existing)
            await DeleteByIdAsync(existing, ct);

        var startPosition = content.CanSeek ? content.Position : 0;
        using var response = await SendWithRetryAsync(
            async tokenCt =>
            {
                if (content.CanSeek)
                    content.Position = startPosition;

                var multipart = new MultipartContent("related");
                var metadata = new ByteArrayContent(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { name })));
                metadata.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                multipart.Add(metadata);

                var media = new StreamContent(new NonDisposingStream(content));
                media.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                multipart.Add(media);

                var request = await CreateRequestAsync(
                    HttpMethod.Post, $"{UploadApi}/files?uploadType=multipart&fields=id", tokenCt);
                request.Content = multipart;
                return request;
            },
            HttpCompletionOption.ResponseContentRead,
            ct,
            retryOnUnauthorized: content.CanSeek);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default)
    {
        var id = await FindIdAsync(NameOf(key), ct)
                 ?? throw new FileNotFoundException("Object not found in Google Drive.", key.Value);

        using var response = await SendWithRetryAsync(
            tokenCt => CreateRequestAsync(
                HttpMethod.Get, $"{Api}/files/{Uri.EscapeDataString(id)}?alt=media", tokenCt),
            HttpCompletionOption.ResponseHeadersRead,
            ct);
        await EnsureSuccessAsync(response, ct);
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

            using var response = await SendWithRetryAsync(
                tokenCt => CreateRequestAsync(HttpMethod.Get, url, tokenCt),
                HttpCompletionOption.ResponseContentRead,
                ct);
            await EnsureSuccessAsync(response, ct);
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
        using var response = await SendWithRetryAsync(
            tokenCt => CreateRequestAsync(HttpMethod.Get, url, tokenCt),
            HttpCompletionOption.ResponseContentRead,
            ct);
        await EnsureSuccessAsync(response, ct);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (!document.RootElement.TryGetProperty("files", out var files) || files.GetArrayLength() == 0)
            return null;
        return files[0].GetProperty("id").GetString();
    }

    private async Task DeleteByIdAsync(string id, CancellationToken ct)
    {
        using var response = await SendWithRetryAsync(
            tokenCt => CreateRequestAsync(
                HttpMethod.Delete, $"{Api}/files/{Uri.EscapeDataString(id)}", tokenCt),
            HttpCompletionOption.ResponseContentRead,
            ct);
        await EnsureSuccessAsync(response, ct);
    }

    private async Task<HttpResponseMessage> SendWithRetryAsync(
        Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        bool retryOnUnauthorized = true)
    {
        var response = await SendOnceAsync(requestFactory, completionOption, ct);
        if (!retryOnUnauthorized || response.StatusCode != HttpStatusCode.Unauthorized)
            return response;

        response.Dispose();
        await _tokens.InvalidateAsync(Id, ct);
        return await SendOnceAsync(requestFactory, completionOption, ct);
    }

    private async Task<HttpResponseMessage> SendOnceAsync(
        Func<CancellationToken, Task<HttpRequestMessage>> requestFactory,
        HttpCompletionOption completionOption,
        CancellationToken ct)
    {
        using var request = await requestFactory(ct);
        return await _http.SendAsync(request, completionOption, ct);
    }

    private async Task<HttpRequestMessage> CreateRequestAsync(
        HttpMethod method, string url, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, url);
        var token = await _tokens.GetAccessTokenAsync(Id, ct);
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }

    private async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        if (response.StatusCode == HttpStatusCode.Unauthorized)
            await _tokens.InvalidateAsync(Id, ct);

        var body = await response.Content.ReadAsStringAsync(ct);
        if (body.Length > 500)
            body = body[..500] + "...";
        throw new HttpRequestException(
            $"Google Drive API returned {(int)response.StatusCode} ({response.StatusCode}): {body}");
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

    private sealed class NonDisposingStream(Stream inner) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set => inner.Position = value;
        }

        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);
        public override void SetLength(long value) => inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => inner.Write(buffer, offset, count);

        public override Task<int> ReadAsync(
            byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            inner.ReadAsync(buffer, offset, count, cancellationToken);

        public override ValueTask<int> ReadAsync(
            Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            inner.ReadAsync(buffer, cancellationToken);

        public override Task CopyToAsync(
            Stream destination, int bufferSize, CancellationToken cancellationToken) =>
            inner.CopyToAsync(destination, bufferSize, cancellationToken);

        protected override void Dispose(bool disposing)
        {
        }

        public override ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
