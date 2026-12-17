using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// The one SQL definition of "published" for every public read (spec §10, §12). It is the predicate of
/// <see cref="CatalogReader"/> and is derived from <see cref="PublicationPolicy"/> / <see cref="SourceLifecycle"/>, so
/// the API never shows a listing that the exports would leave out. The IN-lists are built from enum names at start-up,
/// never from user input. Every query using it must pass the <c>@grace</c> parameter (see <see cref="Grace"/>).
/// <para>A listing (a version as offered by one source through one link) is published when the source is approved
/// (Active/Degraded/Offline), not quarantined/blocked, rights Permitted; the provenance row is Eligible and not absent
/// longer than the grace period; and the link is not Blocked/Expired with Permitted/Unknown rights. An application is
/// published when it is not merged away and has at least one published listing, its own or one of an application
/// merged into it (<see cref="ApplicationMerges"/>: merged applications are listed under their target).</para>
/// </summary>
public static class PublishedFilter
{
    public static IReadOnlyList<SourceStatus> SourceStatuses { get; } = Enum.GetValues<SourceStatus>().Where(SourceLifecycle.MayPublish).ToList();

    public static IReadOnlyList<TrustState> SourceTrusts { get; } = Enum.GetValues<TrustState>()
        .Where(t => PublicationPolicy.SourceIsPublishable(SourceStatus.Active, t, RightsState.Permitted)).ToList();

    public static IReadOnlyList<RightsState> SourceRights { get; } = Enum.GetValues<RightsState>()
        .Where(r => PublicationPolicy.SourceIsPublishable(SourceStatus.Active, TrustState.Unreviewed, r)).ToList();

    public static IReadOnlyList<Eligibility> Eligibilities { get; } = Enum.GetValues<Eligibility>()
        .Where(e => PublicationPolicy.ListingIsPublishable(e, RightsState.Permitted, LinkState.Available)).ToList();

    public static IReadOnlyList<RightsState> LinkRights { get; } = Enum.GetValues<RightsState>()
        .Where(r => PublicationPolicy.ListingIsPublishable(Eligibility.Eligible, r, LinkState.Available)).ToList();

    public static IReadOnlyList<LinkState> LinkStates { get; } = Enum.GetValues<LinkState>()
        .Where(l => PublicationPolicy.ListingIsPublishable(Eligibility.Eligible, RightsState.Permitted, l)).ToList();

    private static readonly string StatusList = InList(SourceStatuses);
    private static readonly string TrustList = InList(SourceTrusts);
    private static readonly string SourceRightsList = InList(SourceRights);
    private static readonly string EligibilityList = InList(Eligibilities);
    private static readonly string LinkRightsList = InList(LinkRights);
    private static readonly string LinkStateList = InList(LinkStates);

    /// <summary>Cut-off for absent listings: published while AbsentSince is after this instant.</summary>
    public static DateTime Grace(DateTimeOffset now, CatalogOptions options) => now.UtcDateTime.AddDays(-options.AbsentGraceDays);

    /// <summary>Source alias <paramref name="s"/> is publishable (also the rule for the public sources directory).</summary>
    public static string Source(string s) =>
        $"{s}.Status IN ({StatusList}) AND {s}.TrustState IN ({TrustList}) AND {s}.RightsState IN ({SourceRightsList})";

    /// <summary>The joins from a version alias to its provenance (<c>{p}vs</c>), source (<c>{p}s</c>) and link (<c>{p}l</c>).</summary>
    public static string ListingJoins(string version, string p) =>
        $"JOIN VersionSources {p}vs ON {p}vs.VersionId = {version}.Id " +
        $"JOIN Sources {p}s ON {p}s.Id = {p}vs.SourceId " +
        $"JOIN DownloadLinks {p}l ON {p}l.VersionId = {version}.Id AND {p}l.SourceId = {p}vs.SourceId";

    /// <summary>The listing rows joined by <see cref="ListingJoins"/> with prefix <paramref name="p"/> are published.</summary>
    public static string Listing(string p) =>
        $"{Source(p + "s")} AND {p}vs.Eligibility IN ({EligibilityList}) AND ({p}vs.AbsentSince IS NULL OR {p}vs.AbsentSince > @grace) " +
        $"AND {p}l.State IN ({LinkStateList}) AND {p}l.RightsState IN ({LinkRightsList})";

    /// <summary>Version alias <paramref name="version"/> has at least one published listing.</summary>
    public static string VersionPublished(string version, string p = "pv_") =>
        $"EXISTS (SELECT 1 FROM VersionSources {p}vs JOIN Sources {p}s ON {p}s.Id = {p}vs.SourceId " +
        $"JOIN DownloadLinks {p}l ON {p}l.VersionId = {p}vs.VersionId AND {p}l.SourceId = {p}vs.SourceId " +
        $"WHERE {p}vs.VersionId = {version}.Id AND {Listing(p)})";

    /// <summary>Application alias <paramref name="app"/> is published. <paramref name="extra"/> adds conditions on the
    /// same published listing (aliases <c>{p}var</c>, <c>{p}ver</c>, <c>{p}vs</c>, <c>{p}s</c>, <c>{p}l</c>). The
    /// listing may belong to a variant of an application merged into <paramref name="app"/> (up to
    /// <see cref="ApplicationMerges.MaxDepth"/> hops, the same rule as the exports); each merge depth is its own
    /// EXISTS so the common case (the application's own variants) stays an index lookup on Variants.ApplicationId.</summary>
    public static string AppPublished(string app, string p = "pa_", string? extra = null)
    {
        var condition = Listing(p) + (string.IsNullOrEmpty(extra) ? "" : $" AND {extra}");
        var listing = $"JOIN Versions {p}ver ON {p}ver.VariantId = {p}var.Id {ListingJoins(p + "ver", p)}";
        var sb = new System.Text.StringBuilder();
        sb.Append($"{app}.MergedIntoId IS NULL AND (EXISTS (SELECT 1 FROM Variants {p}var {listing} WHERE {p}var.ApplicationId = {app}.Id AND {condition})");
        for (var depth = 1; depth <= ApplicationMerges.MaxDepth; depth++)
        {
            // {p}m1 is merged into {app}; {p}m2 into {p}m1; ... the variant belongs to the deepest one.
            sb.Append($" OR EXISTS (SELECT 1 FROM Applications {p}m1");
            for (var i = 2; i <= depth; i++) sb.Append($" JOIN Applications {p}m{i} ON {p}m{i}.MergedIntoId = {p}m{i - 1}.Id");
            sb.Append($" JOIN Variants {p}var ON {p}var.ApplicationId = {p}m{depth}.Id {listing} WHERE {p}m1.MergedIntoId = {app}.Id AND {condition})");
        }

        return sb.Append(')').ToString();
    }

    /// <summary>Variant alias <paramref name="variant"/> is listed under application alias <paramref name="app"/>: it
    /// is the application's own variant or a variant of an application merged into it (same rule as
    /// <see cref="AppPublished"/>). For queries that list an application's variants or versions.</summary>
    public static string VariantListedUnder(string variant, string app, string p = "vu_")
    {
        var sb = new System.Text.StringBuilder($"({variant}.ApplicationId = {app}");
        for (var depth = 1; depth <= ApplicationMerges.MaxDepth; depth++)
        {
            sb.Append($" OR {variant}.ApplicationId IN (SELECT {p}m{depth}.Id FROM Applications {p}m1");
            for (var i = 2; i <= depth; i++) sb.Append($" JOIN Applications {p}m{i} ON {p}m{i}.MergedIntoId = {p}m{i - 1}.Id");
            sb.Append($" WHERE {p}m1.MergedIntoId = {app})");
        }

        return sb.Append(')').ToString();
    }

    private static string InList<T>(IEnumerable<T> values) where T : struct, Enum
    {
        var list = values.Select(v => "'" + v + "'").ToList();
        if (list.Count == 0) throw new InvalidOperationException($"Publication policy admits no {typeof(T).Name}.");
        return string.Join(",", list);
    }
}
