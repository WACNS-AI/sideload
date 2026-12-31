using IPAHub.Application.Ports;
using IPAHub.Domain;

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

/// <summary>What <see cref="ISourceAliasStore.ReconcileAliasesAsync"/> changed.</summary>
public readonly record struct AliasChanges(int Added, int Removed);

/// <summary>
/// Keeps the other URLs of a source in <c>SourceAliases</c>, so submissions, discovery and admin approval recognise
/// them as the same source instead of adding a duplicate. Implemented by the source repository.
/// </summary>
public interface ISourceAliasStore
{
    /// <summary>
    /// Makes <paramref name="canonicalUrls"/> the source's aliases: aliases of <paramref name="sourceId"/> that are not in
    /// the list are deleted (the redirect that made them is no longer seen), then each listed URL is added unless it is
    /// already a source's canonical URL or an alias (of any source), or the source already has
    /// <see cref="SourceAliasRules.MaxAliasesPerSource"/> aliases.
    /// </summary>
    Task<AliasChanges> ReconcileAliasesAsync(long sourceId, IReadOnlyCollection<string> canonicalUrls, DateTimeOffset now, CancellationToken ct);
}

/// <summary>Finds sources that serve the same document. Implemented by the source repository.</summary>
public interface ISourceContentLookup
{
    /// <summary>Another source whose current document has this content hash, or null.</summary>
    Task<long?> FindOtherWithContentAsync(long sourceId, string contentHash, CancellationToken ct);
}

public static class SourceAliasRules
{
    /// <summary>Longest URL <c>SourceAliases.Url</c> holds.</summary>
    public const int MaxUrlLength = 2048;

    /// <summary>Most alias rows one source may hold. A leading run of permanent redirects is short (the fetcher's
    /// redirect cap), so this only bounds a misbehaving upstream.</summary>
    public const int MaxAliasesPerSource = 8;

    /// <summary>
    /// The URLs that are aliases of <paramref name="source"/> after a successful fetch that followed
    /// <paramref name="redirects"/>: the targets in the leading run of permanent redirects (301/308), which includes the
    /// final URL when every hop to it was permanent.
    /// <list type="bullet">
    /// <item>Anything after the first temporary redirect is left out: such targets are often per-request signed CDN URLs
    /// and say nothing lasting about the source.</item>
    /// <item>Unless the source is trusted (<see cref="TrustState.PublisherVerified"/> or
    /// <see cref="TrustState.CommunityReviewed"/>), the run ends at the first hop that leaves the source's host: one
    /// unreviewed upstream's 301 must not claim a URL on someone else's host, which would make submissions, discovery and
    /// approval of that URL resolve to this source. Quarantined and blocked sources follow the same-host rule too, so a
    /// same-host move of a blocked repo stays recognised as that blocked source.</item>
    /// <item>Targets with a query string or fragment are skipped (a cache-busting or signed URL would be a new row on every
    /// fetch and may carry a secret), as are the source's own URL, duplicates and URLs over <see cref="MaxUrlLength"/>.</item>
    /// </list>
    /// At most <see cref="MaxAliasesPerSource"/> URLs are returned.
    /// </summary>
    public static IReadOnlyList<string> AliasesFor(SourceRecord source, IEnumerable<FetchRedirect> redirects)
    {
        var aliases = new List<string>();
        var anyHost = source.TrustState is TrustState.PublisherVerified or TrustState.CommunityReviewed;
        var sourceHost = HostOf(source.CanonicalUrl);
        var seen = new HashSet<string>(StringComparer.Ordinal) { source.CanonicalUrl };
        foreach (var hop in redirects)
        {
            if (!hop.IsPermanent) break;
            if (!Uri.TryCreate(hop.ToUrl, UriKind.Absolute, out var target)) break;
            if (!anyHost && (sourceHost is null || !string.Equals(target.Host, sourceHost, StringComparison.OrdinalIgnoreCase))) break;
            if (target.Query.Length > 0 || target.Fragment.Length > 0 || hop.ToUrl.Contains('?') || hop.ToUrl.Contains('#')) continue;
            if (hop.ToUrl.Length <= MaxUrlLength && seen.Add(hop.ToUrl)) aliases.Add(hop.ToUrl);
            if (aliases.Count == MaxAliasesPerSource) break;
        }

        return aliases;
    }

    private static string? HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) ? u.Host : null;
}
