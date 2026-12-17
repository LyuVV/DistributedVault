using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using DistributedVault.Core;
using Microsoft.Extensions.Options;

namespace DistributedVault.Engine.Services;

/// <summary>
/// Refreshes OAuth access tokens from a refresh token kept in the environment.
/// Falls back to a static token when no refresh token is configured.
/// </summary>
internal sealed class OAuthTokenProvider : ITokenProvider, IDisposable
{
    private static readonly Dictionary<string, string> DefaultEndpoints = new(StringComparer.OrdinalIgnoreCase)
    {
        ["gdrive"] = "https://oauth2.googleapis.com/token",
        ["yandex"] = "https://oauth.yandex.ru/token"
    };

    private readonly HttpClient _http;
    private readonly ICredentialStore _credentials;
    private readonly RefreshTokenOptions _options;
    private readonly ITimeProvider _time;
    private readonly ConcurrentDictionary<string, CachedToken> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.OrdinalIgnoreCase);

    public OAuthTokenProvider(
        HttpClient httpClient,
        ICredentialStore credentials,
        IOptions<RefreshTokenOptions> options,
        ITimeProvider time)
    {
        _http = httpClient;
        _credentials = credentials;
        _options = options.Value;
        _time = time;
    }

    public async ValueTask<string?> GetAccessTokenAsync(string providerId, CancellationToken ct = default)
    {
        var refreshToken = await _credentials.GetAsync(VariableName(providerId, "REFRESH_TOKEN"), ct);
        if (string.IsNullOrWhiteSpace(refreshToken))
            return await StaticTokenAsync(providerId, ct);

        if (_cache.TryGetValue(providerId, out var cached) && cached.ExpiresAt > _time.UtcNow)
            return cached.AccessToken;

        var gate = _gates.GetOrAdd(providerId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (_cache.TryGetValue(providerId, out cached) && cached.ExpiresAt > _time.UtcNow)
                return cached.AccessToken;

            var refreshed = await RefreshAsync(providerId, refreshToken, ct);
            _cache[providerId] = refreshed;
            return refreshed.AccessToken;
        }
        finally
        {
            gate.Release();
        }
    }

    public ValueTask InvalidateAsync(string providerId, CancellationToken ct = default)
    {
        _cache.TryRemove(providerId, out _);
        return ValueTask.CompletedTask;
    }

    private async Task<CachedToken> RefreshAsync(
        string providerId, string refreshToken, CancellationToken ct)
    {
        var endpoint = _options.Providers.TryGetValue(providerId, out var configured)
            ? configured.TokenEndpoint
            : string.Empty;
        if (string.IsNullOrWhiteSpace(endpoint) &&
            !DefaultEndpoints.TryGetValue(providerId, out endpoint))
            throw new InvalidOperationException(
                $"No OAuth token endpoint for provider '{providerId}'. " +
                $"Set RefreshTokens:Providers:{providerId}:TokenEndpoint.");

        var clientId = await _credentials.GetAsync(VariableName(providerId, "CLIENT_ID"), ct);
        var clientSecret = await _credentials.GetAsync(VariableName(providerId, "CLIENT_SECRET"), ct);

        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["refresh_token"] = refreshToken
        };
        if (!string.IsNullOrWhiteSpace(clientId))
            form["client_id"] = clientId;
        if (!string.IsNullOrWhiteSpace(clientSecret))
            form["client_secret"] = clientSecret;

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = new FormUrlEncodedContent(form)
        };
        using var response = await _http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            if (body.Length > 500)
                body = body[..500] + "...";
            throw new HttpRequestException(
                $"Token refresh for '{providerId}' failed: {(int)response.StatusCode} {response.StatusCode}: {body}");
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(
                $"Token endpoint for '{providerId}' returned invalid JSON.", ex);
        }

        using (document)
        {
            if (!document.RootElement.TryGetProperty("access_token", out var tokenNode))
                throw new InvalidDataException(
                    $"Token endpoint for '{providerId}' returned no access_token.");

            var accessToken = tokenNode.GetString()
                              ?? throw new InvalidDataException(
                                  $"Token endpoint for '{providerId}' returned an empty access_token.");
            var expiresIn = document.RootElement.TryGetProperty("expires_in", out var expiresNode) &&
                            expiresNode.TryGetInt64(out var parsed) && parsed > 0
                ? parsed
                : 3600;

            var lifetime = Math.Max(30, expiresIn - Math.Min(60, expiresIn / 10));
            return new CachedToken(accessToken, _time.UtcNow.AddSeconds(lifetime));
        }
    }

    public void Dispose()
    {
        foreach (var gate in _gates.Values)
            gate.Dispose();
        _gates.Clear();
    }

    private async ValueTask<string?> StaticTokenAsync(string providerId, CancellationToken ct)
    {
        var token = await _credentials.GetAsync(VariableName(providerId, "TOKEN"), ct);
        if (!string.IsNullOrWhiteSpace(token))
            return token;

        if (string.Equals(providerId, "github", StringComparison.OrdinalIgnoreCase))
        {
            token = Environment.GetEnvironmentVariable("GITHUB_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                return token;
            token = Environment.GetEnvironmentVariable("GH_TOKEN");
            if (!string.IsNullOrWhiteSpace(token))
                return token;
        }
        return null;
    }

    internal static string VariableName(string providerId, string suffix)
    {
        var builder = new StringBuilder("DV_PROVIDER_");
        foreach (var c in providerId)
            builder.Append(char.IsLetterOrDigit(c) ? char.ToUpperInvariant(c) : '_');
        return builder.Append('_').Append(suffix).ToString();
    }

    private sealed record CachedToken(string AccessToken, DateTimeOffset ExpiresAt);
}
