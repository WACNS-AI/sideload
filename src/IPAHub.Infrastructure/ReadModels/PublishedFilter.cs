using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.Infrastructure.ReadModels;

/// <summary>
/// The one SQL definition of "published" for every public read (spec §10, §12). It is the predicate of
/// <see cref="CatalogReader"/> and is derived from <see cref="PublicationPolicy"/> / <see cref="SourceLifecycle"/>, so
/// the API never shows a listing that the exports would leave out. The IN-lists are built from enum names at start-up,
/// never from user input. Every query using it must pass the <c>@grace</c> parameter (see <see cref="Grace"/>).
/// <para>A listing (a version as offered by one source through one link) is published when the source is approved
/// (Active/Degraded/Offline), not quarantined/blocked, rights Permitted and Listed (an Unlisted source is never public:
/// <see cref="SourceVisibility"/>); the provenance row is Eligible and not absent
/// longer than the grace period; and the link is not Blocked/Expired with Permitted/Unknown rights and not retired
/// (<c>DownloadLinks.RetiredAt</c>: the source still lists the version but no longer this URL). An application is
/// published when it is not merged away and has at least one published listing, its own or one of an application
/// merged into it (<see cref="ApplicationMerges"/>: merged applications are listed under their target).</para>
/// <para>Placeholders (<c>UnlistedOnly = 1</c>: an Applications, Variants or Versions row an Unlisted source created and no
/// Listed source has adopted yet, see <see cref="CatalogWriter"/>) are never published, whatever made a listing row on
/// them Eligible (a moderation include or restore, an unmerge, a rights grant): the version is checked wherever a listing
/// is joined to it (<see cref="ListingJoins"/>, <see cref="MergedListingJoins"/>, <see cref="VersionPublished"/>), the
/// variant and the application wherever the predicate has them (<see cref="OwnListing"/>, <see cref="MergedListingFrom"/>).
/// A Listed source's observation adopts a placeholder's application, variant and version together, so a version that
/// is not a placeholder never belongs to a variant or application that is. With no Unlisted source every flag is 0 and
/// nothing changes.</para>
/// </summary>
public static class PublishedFilter
{
    public static IReadOnlyList<SourceStatus> SourceStatuses { get; } = Enum.GetValues<SourceStatus>().Where(SourceLifecycle.MayPublish).ToList();

    public static IReadOnlyList<TrustState> SourceTrusts { get; } = Enum.GetValues<TrustState>()
        .Where(t => PublicationPolicy.SourceIsPublishable(SourceStatus.Active, t, RightsState.Permitted, SourceVisibility.Listed)).ToList();

    public static IReadOnlyList<RightsState> SourceRights { get; } = Enum.GetValues<RightsState>()
        .Where(r => PublicationPolicy.SourceIsPublishable(SourceStatus.Active, TrustState.Unreviewed, r, SourceVisibility.Listed)).ToList();

    /// <summary>The visibilities a public source may have (Listed only). A value the column does not hold, or that this
    /// list does not name, never matches: an Unlisted source fails every query built on <see cref="Source"/>.</summary>
    public static IReadOnlyList<SourceVisibility> SourceVisibilities { get; } = Enum.GetValues<SourceVisibility>()
        .Where(v => PublicationPolicy.SourceIsPublishable(SourceStatus.Active, TrustState.Unreviewed, RightsState.Permitted, v)).ToList();

    public static IReadOnlyList<Eligibility> Eligibilities { get; } = Enum.GetValues<Eligibility>()
        .Where(e => PublicationPolicy.ListingIsPublishable(e, RightsState.Permitted, LinkState.Available)).ToList();

    public static IReadOnlyList<RightsState> LinkRights { get; } = Enum.GetValues<RightsState>()
        .Where(r => PublicationPolicy.ListingIsPublishable(Eligibility.Eligible, r, LinkState.Available)).ToList();

    public static IReadOnlyList<LinkState> LinkStates { get; } = Enum.GetValues<LinkState>()
        .Where(l => PublicationPolicy.ListingIsPublishable(Eligibility.Eligible, RightsState.Permitted, l)).ToList();

    private static readonly string StatusList = InList(SourceStatuses);
    private static readonly string TrustList = InList(SourceTrusts);
    private static readonly string SourceRightsList = InList(SourceRights);
    private static readonly string VisibilityList = InList(SourceVisibilities);
    private static readonly string EligibilityList = InList(Eligibilities);
    private static readonly string LinkRightsList = InList(LinkRights);
    private static readonly string LinkStateList = InList(LinkStates);

    /// <summary>Cut-off for absent listings: published while AbsentSince is after this instant.</summary>
    public static DateTime Grace(DateTimeOffset now, CatalogOptions options) => now.UtcDateTime.AddDays(-options.AbsentGraceDays);

    /// <summary>Source alias <paramref name="s"/> is publishable (also the rule for the public sources directory): the
    /// rights rule and Listed. Every public read goes through this, so an Unlisted source is hidden from all of them.</summary>
    public static string Source(string s) =>
        $"{s}.Status IN ({StatusList}) AND {s}.TrustState IN ({TrustList}) AND {s}.RightsState IN ({SourceRightsList}) " +
        $"AND {s}.Visibility IN ({VisibilityList})";

    /// <summary>The joins from a version alias to its provenance (<c>{p}vs</c>), source (<c>{p}s</c>) and link (<c>{p}l</c>).
    /// A placeholder version (<c>UnlistedOnly = 1</c>) joins nothing.</summary>
    public static string ListingJoins(string version, string p) =>
        $"JOIN VersionSources {p}vs ON {p}vs.VersionId = {version}.Id AND {version}.UnlistedOnly = 0 " +
        $"JOIN Sources {p}s ON {p}s.Id = {p}vs.SourceId " +
        $"JOIN DownloadLinks {p}l ON {p}l.VersionId = {version}.Id AND {p}l.SourceId = {p}vs.SourceId";

    /// <summary>The listing rows joined by <see cref="ListingJoins"/> with prefix <paramref name="p"/> are published.</summary>
    public static string Listing(string p) =>
        $"{Source(p + "s")} AND {p}vs.Eligibility IN ({EligibilityList}) AND ({p}vs.AbsentSince IS NULL OR {p}vs.AbsentSince > @grace) " +
        $"AND {p}l.State IN ({LinkStateList}) AND {p}l.RightsState IN ({LinkRightsList}) AND {p}l.RetiredAt IS NULL";

    /// <summary>Version alias <paramref name="version"/> is not a placeholder and has at least one published listing.
    /// <paramref name="extra"/> adds a condition on that same listing (aliases <c>{p}vs</c>, <c>{p}s</c>, <c>{p}l</c>).</summary>
    public static string VersionPublished(string version, string p = "pv_", string? extra = null) =>
        $"{version}.UnlistedOnly = 0 AND EXISTS (SELECT 1 FROM VersionSources {p}vs JOIN Sources {p}s ON {p}s.Id = {p}vs.SourceId " +
        $"JOIN DownloadLinks {p}l ON {p}l.VersionId = {p}vs.VersionId AND {p}l.SourceId = {p}vs.SourceId " +
        $"WHERE {p}vs.VersionId = {version}.Id AND {Listing(p)}{(extra is null ? "" : " AND " + extra)})";

    /// <summary>Application alias <paramref name="app"/> is published. <paramref name="extra"/> adds conditions on the
    /// same published listing (aliases <c>{p}var</c>, <c>{p}ver</c>, <c>{p}vs</c>, <c>{p}s</c>, <c>{p}l</c>). The
    /// listing may belong to a variant of an application merged into <paramref name="app"/> (up to
    /// <see cref="ApplicationMerges.MaxDepth"/> hops, the same rule as the exports): <see cref="OwnListing"/> OR
    /// <see cref="MergedListing"/>. For per-application checks and whole-catalog aggregates; a keyset list that must
    /// stay a semi-join or an index walk uses <see cref="OwnPublished"/> and <see cref="MergeOnlyPublished"/> as two
    /// arms instead (an OR of EXISTS can never become a semi-join).</summary>
    public static string AppPublished(string app, string p = "pa_", string? extra = null) =>
        $"{app}.MergedIntoId IS NULL AND ({OwnListing(app, p, extra)} OR {MergedArms(app, p, extra)})";

    /// <summary>Application alias <paramref name="app"/> is not merged away and has a published listing (with
    /// <paramref name="extra"/>) of its own variants: the predicate as it was before merges were followed, kept as the
    /// hot path of the lists (an index lookup on Variants.ApplicationId, or a semi-join from a selective filter).</summary>
    public static string OwnPublished(string app, string p = "pa_", string? extra = null) =>
        $"{app}.MergedIntoId IS NULL AND {OwnListing(app, p, extra)}";

    /// <summary>Application alias <paramref name="app"/> is published only through applications merged into it: no own
    /// listing matches, a merged one does. Disjoint from <see cref="OwnPublished"/>, and together they are exactly
    /// <see cref="AppPublished"/>. Meant for rows driven from <see cref="MergeTargets"/>.</summary>
    public static string MergeOnlyPublished(string app, string p = "pa_", string? extra = null) =>
        $"{app}.MergedIntoId IS NULL AND NOT {OwnListing(app, p, extra)} AND {MergedListing(app, p, extra)}";

    /// <summary>A published listing (with <paramref name="extra"/>) of a variant of <paramref name="app"/> itself.</summary>
    public static string OwnListing(string app, string p = "pa_", string? extra = null) =>
        $"EXISTS (SELECT 1 FROM Variants {p}var JOIN Versions {p}ver ON {p}ver.VariantId = {p}var.Id {ListingJoins(p + "ver", p)} " +
        $"WHERE {p}var.ApplicationId = {app}.Id AND {app}.UnlistedOnly = 0 AND {p}var.UnlistedOnly = 0 AND {Condition(p, extra)})";

    /// <summary>A published listing (with <paramref name="extra"/>) of a variant of an application merged into
    /// <paramref name="app"/>, one EXISTS per merge depth.</summary>
    public static string MergedListing(string app, string p = "pa_", string? extra = null) => $"({MergedArms(app, p, extra)})";

    private static string MergedArms(string app, string p, string? extra) =>
        string.Join(" OR ", Enumerable.Range(1, ApplicationMerges.MaxDepth)
            .Select(depth => $"EXISTS (SELECT 1 {MergedListingFrom(app, p, depth)} AND {Condition(p, extra)})"));

    private static string Condition(string p, string? extra) => Listing(p) + (string.IsNullOrEmpty(extra) ? "" : $" AND {extra}");

    /// <summary>
    /// FROM and WHERE (open for more conditions) over the listings of the variants of applications merged into
    /// <paramref name="app"/> at merge depth <paramref name="depth"/>: <c>{p}m1</c> is merged into the application,
    /// <c>{p}m2</c> into <c>{p}m1</c>, ... and the variant (<c>{p}var</c>) belongs to the deepest one; listing aliases
    /// as in <see cref="ListingJoins"/>. A placeholder <paramref name="app"/> has no such listing.
    /// </summary>
    public static string MergedListingFrom(string app, string p, int depth) =>
        $"{MergedListingJoins(p, depth)} WHERE {p}m1.MergedIntoId = {app}.Id AND {app}.UnlistedOnly = 0";

    /// <summary>
    /// <c>FROM Applications {p}m1</c> and the joins down a merge chain of <paramref name="depth"/> hops to the
    /// variants (<c>{p}var</c>) of the deepest application and their listings; the caller adds a WHERE on
    /// <c>{p}m1.MergedIntoId</c>. The join order is fixed from the merge index (<c>Applications.MergedIntoId</c>, almost
    /// always no row): left to itself MySQL starts from the few Sources rows and reads every listing of every source
    /// for each probe, because a mostly-NULL column looks unselective. Placeholder variants and versions join nothing.
    /// </summary>
    public static string MergedListingJoins(string p, int depth)
    {
        var sb = new System.Text.StringBuilder($"FROM Applications {p}m1");
        for (var i = 2; i <= depth; i++) sb.Append($" STRAIGHT_JOIN Applications {p}m{i} ON {p}m{i}.MergedIntoId = {p}m{i - 1}.Id");
        return sb.Append($" STRAIGHT_JOIN Variants {p}var ON {p}var.ApplicationId = {p}m{depth}.Id AND {p}var.UnlistedOnly = 0")
            .Append($" STRAIGHT_JOIN Versions {p}ver ON {p}ver.VariantId = {p}var.Id AND {p}ver.UnlistedOnly = 0")
            .Append($" STRAIGHT_JOIN VersionSources {p}vs ON {p}vs.VersionId = {p}ver.Id")
            .Append($" STRAIGHT_JOIN Sources {p}s ON {p}s.Id = {p}vs.SourceId")
            .Append($" STRAIGHT_JOIN DownloadLinks {p}l ON {p}l.VersionId = {p}ver.Id AND {p}l.SourceId = {p}vs.SourceId")
            .ToString();
    }

    /// <summary>An aggregate over the published listings of application alias <paramref name="app"/>, its own and those
    /// of applications merged into it: the greatest of <paramref name="aggregate"/> (a MAX over aliases with prefix
    /// <paramref name="p"/>) per merge depth, <paramref name="none"/> when there is no listing at all.</summary>
    public static string ListingMax(string app, string p, string aggregate, string none)
    {
        var parts = new List<string>
        {
            $"COALESCE((SELECT {aggregate} FROM Variants {p}var JOIN Versions {p}ver ON {p}ver.VariantId = {p}var.Id " +
            $"{ListingJoins(p + "ver", p)} WHERE {p}var.ApplicationId = {app}.Id AND {app}.UnlistedOnly = 0 AND {p}var.UnlistedOnly = 0 " +
            $"AND {Listing(p)}), {none})",
        };
        for (var depth = 1; depth <= ApplicationMerges.MaxDepth; depth++)
            parts.Add($"COALESCE((SELECT {aggregate} {MergedListingFrom(app, p, depth)} AND {Listing(p)}), {none})");
        return $"GREATEST({string.Join(", ", parts)})";
    }

    /// <summary>Derived table <c>mt(Id)</c>: every application something is merged into (few rows, read from the merge
    /// index). Drives <see cref="MergeOnlyPublished"/> arms whatever the optimizer switches of the statement.</summary>
    public const string MergeTargets = "(SELECT DISTINCT mt_a.MergedIntoId AS Id FROM Applications mt_a WHERE mt_a.MergedIntoId IS NOT NULL) mt";

    /// <summary>Joins from the application column <paramref name="ownerColumn"/> of a variant along its merge chain
    /// (aliases <c>{p}o</c>, <c>{p}t1</c> ... <c>{p}t{MaxDepth}</c>, primary-key lookups only), for
    /// <see cref="ListedUnder"/>. <paramref name="join"/> is the keyword joining the owner (JOIN or STRAIGHT_JOIN).</summary>
    public static string ListedUnderJoins(string ownerColumn, string p = "lu_", string join = "JOIN")
    {
        var sb = new System.Text.StringBuilder($"{join} Applications {p}o ON {p}o.Id = {ownerColumn}");
        for (var i = 1; i <= ApplicationMerges.MaxDepth; i++)
            sb.Append($" LEFT JOIN Applications {p}t{i} ON {p}t{i}.Id = {(i == 1 ? p + "o" : p + "t" + (i - 1))}.MergedIntoId");
        return sb.ToString();
    }

    /// <summary>The id of the application a variant is listed under (<see cref="ApplicationMerges.Resolve"/> in SQL):
    /// its owner when not merged, else the end of the owner's merge chain; NULL for a cyclic or too long chain. Needs
    /// <see cref="ListedUnderJoins"/> with the same prefix.</summary>
    public static string ListedUnder(string p = "lu_")
    {
        var sb = new System.Text.StringBuilder($"(CASE WHEN {p}o.MergedIntoId IS NULL THEN {p}o.Id");
        for (var i = 1; i <= ApplicationMerges.MaxDepth; i++) sb.Append($" WHEN {p}t{i}.MergedIntoId IS NULL THEN {p}t{i}.Id");
        return sb.Append(" END)").ToString();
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
