using IPAHub.Application.Ports;

namespace IPAHub.Application.Ingestion;

/// <summary>One redirect a fetch followed: from <paramref name="FromUrl"/> to <paramref name="ToUrl"/> (both canonical,
/// see <c>UrlCanonicalizer</c>) with the redirect's HTTP status.</summary>
public sealed record FetchRedirect(string FromUrl, string ToUrl, int HttpStatus)
{
    /// <summary>301 Moved Permanently or 308 Permanent Redirect: the upstream says the document lives at
    /// <see cref="ToUrl"/> now. 302/303/307 are temporary and say nothing about the source's identity.</summary>
    public bool IsPermanent => HttpStatus is 301 or 308;
}

/// <summary>
/// A fetcher that also reports the redirects it followed. Implemented by the real <c>SafeFetcher</c>; ingestion uses it
/// when the registered <see cref="ISafeFetcher"/> offers it and falls back to the plain fetch otherwise.
/// </summary>
public interface IRedirectReportingFetcher
{
    /// <summary>The same fetch as <see cref="ISafeFetcher.GetAsync"/>; every redirect hop that was followed is added to
    /// <paramref name="redirects"/> in order, once its target passed the URL checks.</summary>
    Task<FetchResponse> GetAsync(FetchRequest request, ICollection<FetchRedirect> redirects, CancellationToken ct);
}

/// <summary>
/// Records other URLs of a source in <c>SourceAliases</c>, so submissions, discovery and admin approval recognise
/// them as the same source instead of adding a duplicate. Implemented by the source repository.
/// </summary>
public interface ISourceAliasStore
{
    /// <summary>Adds each canonical URL as an alias of <paramref name="sourceId"/>, skipping URLs that are already a
    /// source's canonical URL or already an alias (of any source). Returns the number of rows added.</summary>
    Task<int> AddAliasesAsync(long sourceId, IReadOnlyCollection<string> canonicalUrls, DateTimeOffset now, CancellationToken ct);
}

public static class SourceAliasRules
{
    /// <summary>Longest URL <c>SourceAliases.Url</c> holds.</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>
    /// The URLs to record as aliases after a successful fetch of <paramref name="canonicalUrl"/>: the target of every
    /// hop in the leading run of permanent redirects (301/308), which includes the final URL when every hop to it was
    /// permanent. Anything after the first temporary redirect is left out: such targets are often per-request signed
    /// CDN URLs (a new one on every fetch) and say nothing lasting about the source. The source's own URL and
    /// duplicates are skipped.
    /// </summary>
    public static IReadOnlyList<string> AliasesFor(string canonicalUrl, IEnumerable<FetchRedirect> redirects)
    {
        var aliases = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { canonicalUrl };
        foreach (var hop in redirects)
        {
            if (!hop.IsPermanent) break;
            if (hop.ToUrl.Length <= MaxUrlLength && seen.Add(hop.ToUrl)) aliases.Add(hop.ToUrl);
        }

        return aliases;
    }
}
