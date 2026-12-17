using System.Collections.Concurrent;
using System.Text.Encodings.Web;
using IPAHub.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;

namespace IPAHub.Host.Security;

/// <summary>
/// "ApiKey" scheme: reads <c>Authorization: Bearer ihk_…</c> or <c>X-Api-Key: ihk_…</c>, looks the key up by SHA-256,
/// and rejects malformed, unknown, revoked or expired keys and keys whose creator is disabled or no longer an Owner.
/// Scopes become "scope" claims; keys carry no role claims (<see cref="SecurityPrincipals.ForApiKey"/>). Never logs the key.
/// </summary>
public sealed class ApiKeyAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IApiKeyStore keys,
    ApiKeyUsageTracker usage,
    TimeProvider clock) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string HeaderName = "X-Api-Key";
    private const string BearerPrefix = "Bearer ";

    /// <summary>The raw key from the request, or null when none is present. Bearer tokens that are not IPAHub keys are
    /// left alone.</summary>
    public static string? ReadKey(HttpRequest request)
    {
        var header = request.Headers[HeaderName].ToString();
        if (header.Length > 0) return header.Trim();
        var auth = request.Headers.Authorization.ToString();
        if (auth.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var token = auth[BearerPrefix.Length..].Trim();
            if (token.StartsWith(ApiKeyFormat.Marker, StringComparison.Ordinal)) return token;
        }

        return null;
    }

    public static bool HasKey(HttpRequest request) => ReadKey(request) is not null;

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var raw = ReadKey(Request);
        if (raw is null) return AuthenticateResult.NoResult();
        if (!ApiKeyFormat.TryParse(raw, out _)) return AuthenticateResult.Fail("Malformed API key.");

        var match = await keys.FindByHashAsync(ApiKeyFormat.Hash(raw), Context.RequestAborted);
        var now = clock.GetUtcNow();
        if (match is null || !match.Key.IsActiveAt(now) || match.CreatorDisabledOrDemoted)
        {
            Logger.LogInformation("Rejected an unknown, revoked or expired API key, or one whose creator is disabled or no longer an Owner");
            return AuthenticateResult.Fail("Invalid API key.");
        }

        if (usage.ShouldTouch(match.Key.Id, now))
            await keys.TouchAsync(match.Key.Id, now, usage.Interval, Context.RequestAborted);

        var principal = SecurityPrincipals.ForApiKey(match.Key);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.WWWAuthenticate = "Bearer";
        return Task.CompletedTask;
    }
}

/// <summary>Throttles LastUsedAt writes to one per key per interval per process.</summary>
public sealed class ApiKeyUsageTracker(IOptions<SecurityOptions> options)
{
    private readonly ConcurrentDictionary<long, DateTimeOffset> _last = new();

    public TimeSpan Interval { get; } = TimeSpan.FromSeconds(Math.Max(1, options.Value.ApiKeyTouchSeconds));

    public bool ShouldTouch(long keyId, DateTimeOffset now)
    {
        var due = true;
        _last.AddOrUpdate(keyId, now, (_, prev) =>
        {
            if (now - prev < Interval)
            {
                due = false;
                return prev;
            }

            return now;
        });
        return due;
    }
}
