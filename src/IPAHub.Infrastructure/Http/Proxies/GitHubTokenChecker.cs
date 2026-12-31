using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Http.Proxies;

public interface IGitHubTokenChecker
{
    Task<TokenCheck> CheckAsync(string token, CancellationToken ct);
}

/// <summary>
/// Asks GitHub whether a token is valid and harmless. Everything Sideload fetches can become public, and anyone may
/// submit a source address, so a token that can read a private repository, or that carries any scope, is refused.
/// </summary>
public sealed class GitHubTokenChecker(IOptions<FetcherOptions> fetcher, TimeProvider clock) : IGitHubTokenChecker
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private const int MaxBody = 256 * 1024;

    internal Uri BaseAddress { get; init; } = new("https://" + OutboundExits.GitHubHost);

    public async Task<TokenCheck> CheckAsync(string token, CancellationToken ct)
    {
        using var client = ProxyConnections.CreateClient(null, fetcher.Value);
        client.MaxResponseContentBufferSize = MaxBody;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(Timeout);
        try
        {
            // The rate limit answer does not count against the limit.
            using var limit = await SendAsync(client, "/rate_limit", token, cts.Token);
            if (limit.StatusCode == HttpStatusCode.Unauthorized) return Done(false, "GitHub refused the token (HTTP 401): it is wrong, expired or revoked");
            if (!limit.IsSuccessStatusCode) return Done(false, $"GitHub answered HTTP {(int)limit.StatusCode}");
            if (limit.Headers.TryGetValues("X-OAuth-Scopes", out var scopes) && scopes.Any(s => !string.IsNullOrWhiteSpace(s)))
                return Done(false, "The token has scopes. Use one without any scope");

            using var repos = await SendAsync(client, "/user/repos?visibility=private&per_page=1", token, cts.Token);
            if (repos.IsSuccessStatusCode)
            {
                using var list = JsonDocument.Parse(await repos.Content.ReadAsByteArrayAsync(cts.Token));
                if (list.RootElement.ValueKind != JsonValueKind.Array) return Done(false, "GitHub gave an unexpected answer");
                if (list.RootElement.GetArrayLength() > 0) return Done(false, "The token can read private repositories. Limit it to public ones");
            }
            // 403 and 404: the token may not list repositories at all, which is fine.
            else if (repos.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.NotFound))
                return Done(false, $"GitHub answered HTTP {(int)repos.StatusCode}");

            using var doc = JsonDocument.Parse(await limit.Content.ReadAsByteArrayAsync(cts.Token));
            var core = doc.RootElement.GetProperty("resources").GetProperty("core");
            return Done(true, $"{core.GetProperty("remaining").GetInt64()} of {core.GetProperty("limit").GetInt64()} requests left this hour");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Done(false, "GitHub did not answer in time");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException or BlockedDestinationException)
        {
            return Done(false, "GitHub could not be reached");
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return Done(false, "GitHub gave an unexpected answer");
        }

        TokenCheck Done(bool ok, string message) => new(ok, message, clock.GetUtcNow());
    }

    private Task<HttpResponseMessage> SendAsync(HttpClient client, string path, string token, CancellationToken ct)
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, new Uri(BaseAddress, path));
        msg.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        msg.Headers.Accept.ParseAdd("application/vnd.github+json");
        return client.SendAsync(msg, ct);
    }
}
