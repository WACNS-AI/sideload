namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>
/// The site under test. Every test in this project is skipped unless SIDELOAD_E2E_BASE_URL is set (for example
/// https://sideload.wacns.com or http://localhost:5080), so a normal <c>dotnet test</c> run is unchanged.
/// </summary>
public static class LiveSite
{
    public const string BaseUrlVariable = "SIDELOAD_E2E_BASE_URL";
    public const string SkipReason = BaseUrlVariable + " is not set.";

    /// <summary>The base URL without a trailing slash, or null when end-to-end tests are not configured.</summary>
    public static Uri? BaseUrl { get; } = Parse(Environment.GetEnvironmentVariable(BaseUrlVariable));

    public static bool Configured => BaseUrl is not null;

    public static Uri Url(string path) => new(BaseUrl ?? throw new InvalidOperationException(SkipReason), path);

    public static bool IsSameOrigin(string url) =>
        BaseUrl is not null && Uri.TryCreate(url, UriKind.Absolute, out var u)
        && Uri.Compare(u, BaseUrl, UriComponents.SchemeAndServer, UriFormat.Unescaped, StringComparison.OrdinalIgnoreCase) == 0;

    private static Uri? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException($"{BaseUrlVariable} must be an absolute http(s) URL, got '{value}'.");
        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }
}

/// <summary>A fact that runs only against a configured live site.</summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (!LiveSite.Configured) Skip = LiveSite.SkipReason;
    }
}

/// <summary>A theory that runs only against a configured live site.</summary>
public sealed class LiveTheoryAttribute : TheoryAttribute
{
    public LiveTheoryAttribute()
    {
        if (!LiveSite.Configured) Skip = LiveSite.SkipReason;
    }
}
