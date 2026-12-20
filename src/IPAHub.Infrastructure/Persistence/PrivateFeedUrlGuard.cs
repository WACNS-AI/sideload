using IPAHub.Application.Publication.PrivateFeed;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Refuses a private feed URL (<c>/private/&lt;token&gt;/&lt;installer&gt;.json</c>, <see cref="PrivateFeedRoutes"/>) wherever a
/// URL can become a discovery candidate or a source: a public submission, a link discovered in a source document, an admin's
/// "Add a source" and the approval of a candidate. Such a row would store the token in clear (the database keeps only its
/// hash), in every backup, and a source approved from it would be fetched through the public edge and publish the
/// unlisted source's apps, its token-bearing URL included, on every public surface.
/// <para>The test is the token's shape, not the host: <c>ihf_</c> followed by at least nine hex characters anywhere in the
/// URL, as written or percent-decoded (<see cref="PrivateFeedToken.Redact"/> matches the same runs). So the site reached
/// under another host name, a mirror or a redirecting short link of a feed URL is refused too, no lookup is made (a probe
/// learns nothing about which tokens exist), and a genuine repository URL carrying such a run is not a realistic case.</para>
/// </summary>
public static class PrivateFeedUrlGuard
{
    /// <summary>The answer when a URL is refused for carrying a private feed token.</summary>
    public const string Refusal = "The URL is a private feed address; it cannot be a source.";

    /// <summary>True when <paramref name="url"/>, as written or percent-decoded, carries a private feed token.</summary>
    public static bool CarriesFeedToken(string? url)
    {
        if (string.IsNullOrEmpty(url)) return false;
        if (HasToken(url)) return true;
        string decoded;
        try
        {
            decoded = Uri.UnescapeDataString(url);
        }
        catch (UriFormatException)
        {
            return false;
        }

        return decoded != url && HasToken(decoded);
    }

    private static bool HasToken(string text) => !string.Equals(PrivateFeedToken.Redact(text), text, StringComparison.Ordinal);
}
