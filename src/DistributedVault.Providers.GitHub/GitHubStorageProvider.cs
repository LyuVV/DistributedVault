using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using DistributedVault.Core;

namespace DistributedVault.Providers.GitHub;

/// <summary>
/// Stores encrypted containers as files in a GitHub repository using the Contents API.
/// The repository sees only opaque paths and base64 ciphertext.
/// </summary>
public sealed class GitHubStorageProvider : IStorageProvider
{
    private const string Api = "https://api.github.com";
    private const long MaxFileSize = 100L * 1024 * 1024;

    private readonly HttpClient _http;
    private readonly IProviderSettings _settings;
    private string? _branch;

    public GitHubStorageProvider(HttpClient httpClient, IProviderSettings settings)
    {
        _http = httpClient;
        _settings = settings;
    }

    public string Id => "github";

    public ProviderCapabilities Capabilities { get; } = new(MaxFileSize);

    public async Task PutAsync(ObjectKey key, Stream content, CancellationToken ct = default)
    {
        var path = BuildPath(key);
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        if (bytes.Length > MaxFileSize)
            throw new InvalidOperationException(
                $"GitHub does not accept files larger than {MaxFileSize} bytes. " +
                "Enable chunking (phase 2) or use a different provider.");

        var branch = await GetBranchAsync(ct);
        string? sha;
        using (var existing = await GetMetadataAsync(path, ct))
            sha = existing?.RootElement.TryGetProperty("sha", out var shaNode) == true
                ? shaNode.GetString()
                : null;

        var body = new Dictionary<string, object?>
        {
            ["message"] = $"DistributedVault: put {key.Value}",
            ["content"] = Convert.ToBase64String(bytes),
            ["branch"] = branch
        };
        if (sha is not null)
            body["sha"] = sha;

        using var request = CreateRequest(HttpMethod.Put, ContentsUrl(path, branch));
        request.Content = JsonContent(body);
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
    }

    public async Task GetAsync(ObjectKey key, Stream destination, CancellationToken ct = default)
    {
        var branch = await GetBranchAsync(ct);
        using var request = CreateRequest(HttpMethod.Get, ContentsUrl(BuildPath(key), branch));
        request.Headers.Accept.Clear();
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github.raw+json"));

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new FileNotFoundException("Object not found in GitHub.", key.Value);
        await EnsureSuccessAsync(response, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await stream.CopyToAsync(destination, ct);
    }

    public async Task DeleteAsync(ObjectKey key, CancellationToken ct = default)
    {
        var path = BuildPath(key);
        string sha;
        using (var metadata = await GetMetadataAsync(path, ct))
        {
            if (metadata is null)
                return;
            if (!metadata.RootElement.TryGetProperty("sha", out var shaNode))
                throw new InvalidDataException("GitHub file metadata does not contain a sha.");
            sha = shaNode.GetString() ?? throw new InvalidDataException("GitHub sha is empty.");
        }

        var branch = await GetBranchAsync(ct);
        var body = new Dictionary<string, object?>
        {
            ["message"] = $"DistributedVault: delete {key.Value}",
            ["sha"] = sha,
            ["branch"] = branch
        };

        using var request = CreateRequest(HttpMethod.Delete, ContentsUrl(path, branch));
        request.Content = JsonContent(body);
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode != HttpStatusCode.NotFound)
            await EnsureSuccessAsync(response, ct);
    }

    public async IAsyncEnumerable<StoredObjectInfo> ListAsync(
        ObjectPrefix prefix,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var parts = prefix.Value.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        var folderParts = parts.Length > 0 ? parts[..^1] : [];
        var keyPrefix = folderParts.Length > 0 ? string.Join('/', folderParts) + "/" : string.Empty;

        await foreach (var item in ListFolderAsync(CombinePath(folderParts), keyPrefix, prefix.Value, ct))
            yield return item;
    }

    public async Task<bool> ExistsAsync(ObjectKey key, CancellationToken ct = default)
    {
        using var metadata = await GetMetadataAsync(BuildPath(key), ct);
        return metadata is not null && metadata.RootElement.TryGetProperty("sha", out _);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async IAsyncEnumerable<StoredObjectInfo> ListFolderAsync(
        string directory,
        string keyPrefix,
        string filter,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var branch = await GetBranchAsync(ct);
        using var request = CreateRequest(HttpMethod.Get, ContentsUrl(directory, branch));
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            yield break;
        await EnsureSuccessAsync(response, ct);

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            yield break;

        foreach (var item in document.RootElement.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            var name = item.GetProperty("name").GetString() ?? string.Empty;
            var type = item.GetProperty("type").GetString();
            if (type == "dir")
            {
                await foreach (var nested in ListFolderAsync(
                                   directory + "/" + name, keyPrefix + name + "/", filter, ct))
                    yield return nested;
                continue;
            }

            var key = ObjectKey.From(keyPrefix + name);
            if (!key.Value.StartsWith(filter, StringComparison.Ordinal))
                continue;

            long? size = item.TryGetProperty("size", out var sizeNode) ? sizeNode.GetInt64() : null;
            // The Contents API does not expose modification time. Repair therefore keeps such
            // objects instead of deleting them as orphans (LastModified == null means "unknown").
            yield return new StoredObjectInfo(key, size, LastModified: null);
        }
    }

    private async Task<JsonDocument?> GetMetadataAsync(string path, CancellationToken ct)
    {
        var branch = await GetBranchAsync(ct);
        using var request = CreateRequest(HttpMethod.Get, ContentsUrl(path, branch));
        using var response = await _http.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        await EnsureSuccessAsync(response, ct);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
    }

    private async Task<string> GetBranchAsync(CancellationToken ct)
    {
        if (_branch is not null)
            return _branch;

        var configured = _settings.GetSetting(Id, "Branch");
        if (!string.IsNullOrWhiteSpace(configured))
            return _branch = configured;

        var (owner, repo) = GetRepository();
        using var request = CreateRequest(HttpMethod.Get, $"{Api}/repos/{Encode(owner)}/{Encode(repo)}");
        using var response = await _http.SendAsync(request, ct);
        await EnsureSuccessAsync(response, ct);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var fromApi = document.RootElement.TryGetProperty("default_branch", out var node)
            ? node.GetString()
            : null;
        return _branch = string.IsNullOrWhiteSpace(fromApi) ? "main" : fromApi;
    }

    private (string Owner, string Repo) GetRepository()
    {
        var owner = _settings.GetSetting(Id, "Owner");
        var repo = _settings.GetSetting(Id, "Repo");
        if (string.IsNullOrWhiteSpace(owner) || string.IsNullOrWhiteSpace(repo))
            throw new InvalidOperationException(
                "GitHub provider requires Settings:Owner and Settings:Repo for provider 'github'.");
        return (owner, repo);
    }

    private string BuildPath(ObjectKey key) =>
        CombinePath(key.Value.Split('/', StringSplitOptions.RemoveEmptyEntries));

    private string CombinePath(IReadOnlyList<string> parts)
    {
        var root = _settings.GetRoot(Id).Trim('/');
        var joined = string.Join('/', parts);
        return root.Length > 0 ? root + "/" + joined : joined;
    }

    private string ContentsUrl(string path, string branch)
    {
        var (owner, repo) = GetRepository();
        var encodedPath = string.Join('/',
            path.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Encode));
        return $"{Api}/repos/{Encode(owner)}/{Encode(repo)}/contents/{encodedPath}?ref={Encode(branch)}";
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string url)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("User-Agent", "DistributedVault");
        request.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        var token = Token();
        if (token is not null)
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {token}");
        return request;
    }

    private string? Token()
    {
        foreach (var candidate in new[]
                 {
                     _settings.GetToken(Id),
                     Environment.GetEnvironmentVariable("GITHUB_TOKEN"),
                     Environment.GetEnvironmentVariable("GH_TOKEN")
                 })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
                return candidate;
        }
        return null;
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
            return;

        var body = await response.Content.ReadAsStringAsync(ct);
        if (body.Length > 500)
            body = body[..500] + "...";
        throw new HttpRequestException(
            $"GitHub API returned {(int)response.StatusCode} ({response.StatusCode}): {body}");
    }

    private static StringContent JsonContent(Dictionary<string, object?> body) =>
        new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private static string Encode(string value) => Uri.EscapeDataString(value);
}
