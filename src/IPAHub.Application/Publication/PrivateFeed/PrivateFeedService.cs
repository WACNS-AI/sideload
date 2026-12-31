using IPAHub.Application.Ports;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Contracts;
using IPAHub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Application.Publication.PrivateFeed;

public enum PrivateFeedStatus
{
    Ok,
    /// <summary>One answer for every refusal: malformed, unknown, revoked or rotated token, a source that is not Unlisted
    /// or fails the rights rule, an unknown installer. Which of them it was is never told.</summary>
    NotFound,
}

/// <summary>The answer of <see cref="PrivateFeedService.GetAsync"/>. <see cref="Entries"/> is the number of app entries
/// the exporter wrote to <see cref="Body"/>.</summary>
public sealed record PrivateFeedResult(PrivateFeedStatus Status, byte[] Body, int Entries)
{
    public static PrivateFeedResult NotFound { get; } = new(PrivateFeedStatus.NotFound, [], 0);

    /// <summary>Never prints the body (records print every property by default).</summary>
    public override string ToString() => $"PrivateFeedResult {{ Status = {Status}, Bytes = {Body.Length}, Entries = {Entries} }}";
}

/// <summary>
/// Builds the private feed of an unlisted source: <c>/private/{token}/{installer}.json</c> (spec §10). The token is
/// checked for its format first (a malformed one never reaches the database), then hashed, and from there on only the hash
/// is passed on; the feed URL, the one place the token is written, is built at the very end for the document's
/// <c>sourceURL</c>. The source must be Unlisted and meet the rights rule both at the lookup and when its listings are read
/// (<see cref="IPrivateFeedReader"/>, live database). Nothing is cached, so a rotation, a revocation, a visibility or rights
/// change and a takedown take effect on the next request. The token, its prefix, its hash and the URL are never logged and
/// never put into an exception message.
/// </summary>
public sealed class PrivateFeedService
{
    private readonly ISourceFeedTokenStore _tokens;
    private readonly IPrivateFeedReader _reader;
    private readonly Dictionary<string, ICatalogExporter> _exporters;
    private readonly IOptions<PublicationOptions> _publication;
    private readonly TimeProvider _clock;
    private readonly ILogger<PrivateFeedService> _log;

    public PrivateFeedService(ISourceFeedTokenStore tokens, IPrivateFeedReader reader, IEnumerable<ICatalogExporter> exporters,
        IOptions<PublicationOptions> publication, TimeProvider clock, ILogger<PrivateFeedService> log)
    {
        _tokens = tokens;
        _reader = reader;
        _exporters = new Dictionary<string, ICatalogExporter>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in exporters) _exporters.TryAdd(e.Key, e);
        _publication = publication;
        _clock = clock;
        _log = log;
    }

    public async Task<PrivateFeedResult> GetAsync(string? presentedToken, string? installer, CancellationToken ct)
    {
        if (!PrivateFeedToken.TryNormalize(presentedToken, out var token)) return PrivateFeedResult.NotFound;
        var hash = PrivateFeedToken.Hash(token);

        var source = await _tokens.FindByFeedTokenHashAsync(hash, ct);
        if (source is null || !PublicationPolicy.SourceMayServePrivateFeed(source.Status, source.TrustState, source.RightsState, source.Visibility))
            return PrivateFeedResult.NotFound;

        var key = installer?.Trim().ToLowerInvariant();
        if (key is null || !InstallerKeys.All.Contains(key)) return PrivateFeedResult.NotFound;
        if (!_exporters.TryGetValue(key, out var exporter))
            throw new InvalidOperationException($"No exporter is registered for installer '{key}'.");

        var catalog = await _reader.LoadAsync(source.Id, _clock.GetUtcNow(), ct);
        if (catalog is null) return PrivateFeedResult.NotFound;

        var o = _publication.Value;
        var identity = Identity(o, catalog.Source, key);
        var apps = catalog.Snapshot.Apps;
        byte[] body;
        int entries;
        using (var ms = new MemoryStream())
        {
            // The URL is built here, last, and goes only into the document: the client already holds it, and the
            // AltStore family identifies a source by it.
            var sourceUrl = PrivateFeedRoutes.Url(o.BaseUrl, token, key);
            switch (exporter)
            {
                case ICountingCatalogExporter counting:
                    entries = counting.WriteCounted(ms, apps, identity, catalog.Snapshot, sourceUrl);
                    break;
                case ISourceUrlExporter withUrl:
                    withUrl.Write(ms, apps, identity, catalog.Snapshot, sourceUrl);
                    entries = apps.Count;
                    break;
                default:
                    exporter.Write(ms, apps, identity, catalog.Snapshot);
                    entries = apps.Count;
                    break;
            }

            body = ms.ToArray();
        }

        _log.LogInformation("Served the private feed of source {SourceId} for {Installer}: {Entries} entries", catalog.Source.Id, key, entries);
        return new PrivateFeedResult(PrivateFeedStatus.Ok, body, entries);
    }

    /// <summary>
    /// The repository identity of one source's private feed for one installer: the source's name, and an identifier of its
    /// own, <c>{RepositoryIdentifier}.private.{sourceId}.{installer}</c>, so installers that de-duplicate sources by
    /// identifier (Feather, KSign) keep it apart from the public feeds and from other private feeds. The website is the
    /// public site, never the feed URL. The description is never empty: <c>Publication:Description</c>, or the source's name
    /// when that is not set. The AltStore family writes it as the source's <c>subtitle</c>, and without one AltStore and
    /// SideStore show the stored source URL there, which carries the token. Without <c>Publication:IconUrl</c> the feed shows
    /// its own app's icon, not the Sideload logo.
    /// </summary>
    public static RepositoryIdentity Identity(PublicationOptions o, SourceRecord source, string installer)
    {
        var baseUrl = o.BaseUrl.TrimEnd('/');
        var description = string.IsNullOrWhiteSpace(o.Description) ? source.Name : o.Description;
        return new RepositoryIdentity(source.Name, $"{o.RepositoryIdentifier}.private.{source.Id}.{installer}", baseUrl, o.IconUrl, description,
            string.IsNullOrWhiteSpace(o.Website) ? baseUrl : o.Website)
        {
            IconFromListings = true,
        };
    }
}
