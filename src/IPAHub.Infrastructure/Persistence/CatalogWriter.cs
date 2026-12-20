using System.Data;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Upsert of one source observation (spec §6, §8). Idempotent: applying the same observation twice changes nothing but
/// LastSeenAt. Listings the source stopped listing get AbsentSince (not deleted); the reader keeps publishing them for
/// the grace period. Existing moderation decisions (Excluded, TakenDown) are never overwritten.
/// <para>Batched, not one long transaction: listings are sorted by bundle id and applied in batches of about
/// <see cref="BatchSize"/> listings, each in its own short transaction that first locks the batch's bundle ids
/// (<c>ApplicationBundleLocks</c>, in index order), so two sources ingested at the same time never create two
/// applications for one bundle id and never wait on each other in opposite orders. Shared dimension rows (Developers,
/// Tags) are resolved before the transaction in a short transaction of their own, created only while the source is
/// Listed. A batch that hits a deadlock or a lock wait timeout is retried. Absent marking runs once, after every batch
/// committed, so an interrupted run never marks listings absent; every batch that changed something bumps the catalog
/// revision itself, so committed changes are published even when a later batch fails.</para>
/// <para>The source's rights, trust and status are read inside each batch transaction (<c>FOR SHARE</c>), not taken from
/// the record fetched before the download: an admin rights change either commits before the batch reads it or waits
/// for the batch to commit and then promotes its rows.</para>
/// <para>Links a source stopped listing while it still lists their version are retired (<c>DownloadLinks.RetiredAt</c>)
/// and never published again until the source lists them again.</para>
/// <para>Display metadata (name, subtitle, description, icon, developer, category, screenshots) follows
/// <see cref="DisplayPrecedence"/>: it comes from a publishable source whenever one lists the application, and
/// <c>Applications.DisplaySourceId</c> records which source supplied it.</para>
/// <para>Moderation sticks (spec §10, §11): a provenance row that is inserted or seen again gets the eligibility the
/// standing moderation actions covering it imply (<see cref="ModerationReplay"/>, <see cref="ModerationScope"/>), so a
/// new version of a taken-down application, variant or source is TakenDown, not Eligible; so is a new version of an
/// application merged into a taken-down application (an application action covers its merge group). A restore lifts
/// only the takedowns of its own target, never another scope's.</para>
/// <para>Merges are followed (spec §8): an application is found by bundle id even when it was merged away, so a
/// merged application is never recreated. Its variants stay where they are (the bundle id they carry is the real one)
/// and the reader lists them under the merge target (<see cref="ApplicationMerges"/>), whose freshness is bumped.</para>
/// <para>Upstream corrections are applied (<see cref="VersionMetadata"/>): any source fills a version's unknown release
/// date, minimum OS or changelog, and the version's authority (its only current source, its only publishable current
/// source, or the application's display provider) also corrects known values. Fills, corrections and changed link sizes or claimed hashes count as catalog
/// changes, so they are published without waiting for an unrelated one.</para>
/// <para>Tags are recorded per source (<see cref="ApplicationTagSync"/>): each observation replaces the observing source's
/// tags, and only the tags of the sources that count for an application are published.</para>
/// <para>Unlisted sources (<see cref="SourceVisibility"/>) write nothing a public reader can show. Applications, Variants
/// and Versions rows are shared by every source, so while the source is Unlisted (decided per batch from the Sources row
/// read <c>FOR SHARE</c>; a missing or unknown value reads as Unlisted) the writer creates a missing application, variant or
/// version as a placeholder (<c>UnlistedOnly = 1</c>: the application named by its bundle id, the variant with an empty
/// label, the version without date, minimum OS, changelog or metadata hash), never changes an existing one (an existing
/// version only gets its <c>LastSeenAt</c>; the one exception is a display field it filled for an application while it was
/// Listed: that is withheld as for any source that is not publishable, <see cref="DisplayPrecedence.Withhold"/>, so its
/// forced observation after the change repeats what <see cref="SourcePublicationSweep"/> does), runs no display precedence,
/// writes no screenshots, creates no Developers or
/// Tags rows and keeps no <c>ApplicationTagSources</c> rows. Its own rows are written as for any source
/// (<c>VersionSources</c> with eligibility, absence and moderation replay; <c>DownloadLinks</c>), and what it states is kept
/// with them: per variant in <c>SourceListingMetadata</c>, per version in the <c>Stated*</c> columns of its
/// <c>VersionSources</c> rows. Those are read only by the private feed and are not catalog changes. The first Listed source
/// that observes a placeholder adopts it as if it created it now (its own display metadata, label, version metadata, a new
/// <c>CreatedAt</c>/<c>FirstSeenAt</c>, the flag cleared), so nothing an unlisted source stated, nor when it first listed
/// something, can become public. A Listed source writes NULL stated columns. "A publishable source lists the application"
/// and "another source lists the version" ignore Unlisted sources.</para>
/// </summary>
public sealed class CatalogWriter(Db db) : ICatalogWriter
{
    /// <summary>Listings per batch transaction. One bundle id's listings are never split across batches.</summary>
    public const int BatchSize = 200;

    /// <summary>Attempts per transaction when MySQL reports a deadlock (1213) or a lock wait timeout (1205).</summary>
    public const int MaxAttempts = 4;

    public async Task<ObservationResult> ApplyObservationAsync(SourceRecord source, IReadOnlyList<NormalizedListing> listings,
        DateTimeOffset observedAt, CancellationToken ct)
    {
        var now = observedAt.UtcDateTime;
        var totals = new Counters();
        await using var c = await db.OpenAsync(ct);
        // Developers and Tags are shared dimension rows resolved before the batch transaction (DimensionsAsync), in a short
        // transaction of their own that creates them only while the Sources row, read FOR SHARE, says Listed: never from a
        // record read before the download, which an admin may have made Unlisted since. The batch decides again from the
        // Sources row it reads FOR SHARE: an Unlisted row ignores the ids, and a Listed row without resolved dimensions (the
        // source was made Listed in between) has the batch rolled back, the dimensions resolved and the batch applied again.
        foreach (var batch in Batches(listings, BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var bundles = batch.Select(l => l.CanonicalBundleId).Distinct(StringComparer.Ordinal).ToList();
            // Outside the batch transaction, each in its own short statement: no lock on a shared row is held for long.
            await EnsureBundleLockRowsAsync(c, bundles, ct);
            for (var attempt = 1; ; attempt++)
            {
                var (resolved, developers, tags) = await DimensionsAsync(c, source.Id, batch, now, ct);
                try
                {
                    totals.Add(await InTransactionAsync(c, tx => ApplyBatchAsync(c, tx, source.Id, batch, bundles, developers, tags, resolved, now, ct), ct));
                    break;
                }
                catch (DimensionsNotResolvedException) when (!resolved && attempt < MaxAttempts)
                {
                    // Made Listed between the two transactions: resolve again, now under the Listed row.
                }
            }
        }

        // Listings this source no longer lists: absent observation, not deletion (spec §8). Only after every batch
        // committed, so a run interrupted half-way never marks the listings of its unapplied batches absent.
        var markedAbsent = await InTransactionAsync(c, async tx =>
        {
            var marked = await c.ExecuteAsync(new CommandDefinition("""
                UPDATE VersionSources SET AbsentSince = @now
                WHERE SourceId = @sid AND LastSeenAt < @now AND AbsentSince IS NULL
                """, new { sid = source.Id, now }, tx, cancellationToken: ct));
            if (marked > 0) await BumpRevisionAsync(c, tx, now, ct);
            return marked;
        }, ct);

        return new ObservationResult(listings.Count, totals.NewApps, totals.NewVariants, totals.NewVersions, totals.NewLinks, markedAbsent,
            totals.Changed || markedAbsent > 0);
    }

    /// <summary>
    /// The batches an observation is applied in: listings sorted by bundle id (case-insensitively first, like the
    /// database collation, then ordinally) and variant key, cut into batches of about <paramref name="size"/> listings
    /// without splitting a bundle id (case variants included) across batches.
    /// </summary>
    public static IReadOnlyList<IReadOnlyList<NormalizedListing>> Batches(IReadOnlyList<NormalizedListing> listings, int size)
    {
        size = Math.Max(1, size);
        var batches = new List<IReadOnlyList<NormalizedListing>>();
        var current = new List<NormalizedListing>();
        var groups = listings
            .OrderBy(l => l.CanonicalBundleId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(l => l.CanonicalBundleId, StringComparer.Ordinal)
            .ThenBy(l => l.VariantKey, StringComparer.Ordinal)
            .GroupBy(l => l.CanonicalBundleId, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var items = group.ToList();
            if (current.Count > 0 && current.Count + items.Count > size)
            {
                batches.Add(current);
                current = [];
            }

            current.AddRange(items);
        }

        if (current.Count > 0) batches.Add(current);
        return batches;
    }

    /// <summary>The display input of one bundle id's listings in this observation: per field, the first value in batch
    /// order (variant key order), so several variants of one application do not overwrite each other in turn.</summary>
    public static DisplayInput CombinedDisplay(IReadOnlyList<NormalizedListing> listings, IReadOnlyDictionary<string, long> developers)
    {
        var first = listings[0];
        long? developerId = null;
        foreach (var l in listings)
            if (l.Developer is not null && l.DeveloperKey is { Length: > 0 } key && developers.TryGetValue(key, out var id))
            {
                developerId = id;
                break;
            }

        return new DisplayInput(
            first.Name,
            listings.Select(l => l.Subtitle).FirstOrDefault(s => s is not null),
            listings.Select(l => l.Description).FirstOrDefault(s => s is not null),
            listings.Select(l => l.IconUrl).FirstOrDefault(s => s is not null),
            developerId,
            listings.Select(l => l.Category).FirstOrDefault(cat => cat != AppCategory.Unknown),
            listings.Select(l => l.Screenshots).FirstOrDefault(s => s.Count > 0) ?? []);
    }

    private static readonly IReadOnlyDictionary<string, long> NoDevelopers = new Dictionary<string, long>();
    private static readonly IReadOnlyDictionary<string, int> NoTags = new Dictionary<string, int>();

    /// <summary>A batch found its source Listed while the developer and tag ids were not resolved for it (the record said
    /// otherwise): the batch is rolled back and applied again with them.</summary>
    private sealed class DimensionsNotResolvedException : Exception;

    private static async Task<Counters> ApplyBatchAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, IReadOnlyList<NormalizedListing> batch,
        IReadOnlyList<string> bundles, IReadOnlyDictionary<string, long> developers, IReadOnlyDictionary<string, int> tagIds, bool dimensionsResolved,
        DateTime now, CancellationToken ct)
    {
        var n = new Counters();

        // Serialize per bundle id across concurrent observations: locks taken in index order in one statement, before
        // any other row lock of this transaction, so two batches never wait on each other in opposite orders.
        await c.QueryAsync<string>(new CommandDefinition(
            "SELECT CanonicalBundleId FROM ApplicationBundleLocks WHERE CanonicalBundleId IN @bundles ORDER BY CanonicalBundleId FOR UPDATE",
            new { bundles }, tx, cancellationToken: ct));

        // The source as it is now, not as it was before the fetch. FOR SHARE: a concurrent admin update of the source
        // waits for this batch, then sees (and promotes) its rows.
        var src = await c.QuerySingleOrDefaultAsync<SourceStateRow>(new CommandDefinition(
                      "SELECT Status, TrustState, RightsState, Visibility FROM Sources WHERE Id = @sourceId FOR SHARE", new { sourceId }, tx,
                      cancellationToken: ct))
                  ?? throw new InvalidOperationException($"Source {sourceId} no longer exists.");
        var permitted = EnumText.Parse<RightsState>(src.RightsState) == RightsState.Permitted;
        var authoritative = EnumText.Parse<TrustState>(src.TrustState) == TrustState.PublisherVerified;
        var publishable = src.IsPublishable;
        var defaultEligibility = permitted ? Eligibility.Eligible : Eligibility.PendingReview;
        // Unlisted mode (see the type's summary): fail closed, anything but Listed is Unlisted.
        var unlisted = src.Unlisted;
        if (unlisted)
        {
            developers = NoDevelopers;
            tagIds = NoTags;
        }
        else if (!dimensionsResolved)
        {
            throw new DimensionsNotResolvedException();
        }

        // Loaded once per batch, not per row: the merge graph and the moderation actions that can cover rows of the
        // applications this batch can land in (found by bundle id, merged ones included).
        var merges = await ApplicationMerges.LoadAsync(c, tx, ct);
        var moderation = await ModerationScope.LoadAsync(c, tx, sourceId, bundles, merges, ct);

        var displayMode = new Dictionary<long, DisplayMode>();
        // This source's tags per application it lists in this batch (an empty set removes the tags it stated before).
        var tagsByApp = new SortedDictionary<long, SortedSet<int>>();
        var seenVersions = new HashSet<long>();
        var mergeTargets = new SortedDictionary<long, (DateTime? Latest, bool AnyNew)>();

        // Display metadata first, once per application: a bundle id's listings are combined per application they land
        // on (after an admin split one bundle id has several applications, each keeping its own metadata).
        foreach (var group in batch.GroupBy(l => l.CanonicalBundleId, StringComparer.OrdinalIgnoreCase))
        {
            var resolved = new List<(NormalizedListing Listing, FoundApp? Found)>();
            foreach (var l in group) resolved.Add((l, await FindAppAsync(c, tx, l, ct)));

            if (resolved.Any(r => r.Found is null))
            {
                // A bundle id new to the catalog (the lookup is by bundle id, so no listing of it found anything): every
                // listing of it lands on the application created here.
                if (unlisted)
                {
                    // A placeholder: nothing the source states, named by its bundle id, no display provider.
                    var bundle = resolved[0].Listing.CanonicalBundleId;
                    var placeholderId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO Applications (CanonicalBundleId, DeveloperId, Name, Subtitle, Description, IconUrl, Category, DisplaySourceId,
                          CreatedAt, UpdatedAt, UnlistedOnly)
                        VALUES (@bundle, NULL, @name, NULL, NULL, NULL, @category, NULL, @now, @now, 1);
                        SELECT LAST_INSERT_ID();
                        """, new { bundle, name = Cap(bundle, 200), category = nameof(AppCategory.Unknown), now }, tx, cancellationToken: ct));
                    n.NewApps++;
                    displayMode[placeholderId] = DisplayMode.None;
                    continue;
                }

                var display = CombinedDisplay(group.ToList(), developers);
                var appId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Applications (CanonicalBundleId, DeveloperId, Name, Subtitle, Description, IconUrl, Category, DisplaySourceId, CreatedAt, UpdatedAt)
                    VALUES (@Bundle, @DeveloperId, @Name, @Subtitle, @Description, @IconUrl, @Category, @sourceId, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    Bundle = resolved[0].Listing.CanonicalBundleId,
                    display.DeveloperId,
                    display.Name,
                    display.Subtitle,
                    display.Description,
                    display.IconUrl,
                    Category = display.Category.ToString(),
                    sourceId,
                    now,
                }, tx, cancellationToken: ct));
                n.NewApps++;
                displayMode[appId] = DisplayMode.Replace;
                if (display.Screenshots.Count > 0) await ReplaceScreenshotsAsync(c, tx, appId, sourceId, display.Screenshots, ct);
                continue;
            }

            foreach (var app in resolved.GroupBy(r => r.Found!.AppId))
            {
                var found = app.First().Found!;
                var appId = found.AppId;
                if (unlisted)
                {
                    // Never a display change, whoever supplied it, except that a field this source filled while it was Listed
                    // stops being published (DisplayPrecedence.Withhold, as for any source that is not publishable). The sweep
                    // after the visibility change does the same, but only once and at best effort: this observation, forced by
                    // the change and queued with it, makes it durable.
                    displayMode[appId] = DisplayMode.None;
                    if (await WithholdOwnFieldsAsync(c, tx, found, sourceId, ct)) n.DisplayChanges++;
                    continue;
                }

                var display = CombinedDisplay(app.Select(r => r.Listing).ToList(), developers);
                if (found.UnlistedOnly)
                {
                    // A placeholder an unlisted source created: adopted as if this source created the application now.
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE Applications SET Name = @Name, Subtitle = @Subtitle, Description = @Description, IconUrl = @IconUrl,
                          DeveloperId = @DeveloperId, Category = CASE WHEN CategoryLocked THEN Category ELSE @Category END, DisplaySourceId = @sourceId,
                          SubtitleSourceId = NULL, DescriptionSourceId = NULL, IconSourceId = NULL, DeveloperSourceId = NULL, CategorySourceId = NULL,
                          LatestReleaseDate = NULL, CreatedAt = @now, UpdatedAt = @now, UnlistedOnly = 0
                        WHERE Id = @appId AND UnlistedOnly = 1
                        """, new
                    {
                        display.Name,
                        display.Subtitle,
                        display.Description,
                        display.IconUrl,
                        display.DeveloperId,
                        Category = display.Category.ToString(),
                        sourceId,
                        now,
                        appId,
                    }, tx, cancellationToken: ct));
                    n.NewApps++;
                    displayMode[appId] = DisplayMode.Replace;
                    await ReplaceScreenshotsAsync(c, tx, appId, sourceId, display.Screenshots, ct);
                    continue;
                }

                // Only needed when neither this source nor the recorded provider is publishable (a legacy NULL provider
                // included): a publishable source that lists the application but has not taken over yet must win.
                var publishableListing = !publishable && !found.ProviderPublishable && await PublishableListingExistsAsync(c, tx, appId, ct);
                var suppliers = await SourcesPublishableAsync(c, tx, DisplayPrecedence.FieldSuppliers(found.Current, sourceId), ct);
                var decision = DisplayPrecedence.Decide(found.Current, found.ProviderPublishable, found.ProviderAuthoritative,
                    display, sourceId, publishable, authoritative, publishableListing, id => suppliers.GetValueOrDefault(id));
                displayMode[appId] = decision.Mode;
                if (decision.Display != found.Current)
                {
                    var d = decision.Display;
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE Applications SET Name = @Name, Subtitle = @Subtitle, Description = @Description, IconUrl = @IconUrl,
                          DeveloperId = @DeveloperId, Category = @Category, DisplaySourceId = @DisplaySourceId,
                          SubtitleSourceId = @SubtitleSourceId, DescriptionSourceId = @DescriptionSourceId, IconSourceId = @IconSourceId,
                          DeveloperSourceId = @DeveloperSourceId, CategorySourceId = @CategorySourceId
                        WHERE Id = @appId
                        """, new
                    {
                        d.Name,
                        d.Subtitle,
                        d.Description,
                        d.IconUrl,
                        d.DeveloperId,
                        Category = d.Category.ToString(),
                        d.DisplaySourceId,
                        d.SubtitleSourceId,
                        d.DescriptionSourceId,
                        d.IconSourceId,
                        d.DeveloperSourceId,
                        d.CategorySourceId,
                        appId,
                    }, tx, cancellationToken: ct));
                    n.DisplayChanges++;
                }

                var stored = (await c.QueryAsync<ScreenshotRow>(new CommandDefinition(
                    "SELECT Url, SourceId FROM Screenshots WHERE ApplicationId = @appId ORDER BY SortOrder, Id",
                    new { appId }, tx, cancellationToken: ct))).Select(r => (r.Url, r.SourceId)).ToList();
                // A set from another source that is not publishable now is never shown: a filling source may replace it.
                var storedPublishable = true;
                if (decision.Mode == DisplayMode.Fill && display.Screenshots.Count > 0)
                {
                    var storedFrom = stored.Where(r => r.SourceId is { } id && id != sourceId).Select(r => r.SourceId!.Value).Distinct().ToList();
                    if (storedFrom.Count > 0)
                    {
                        var storedSources = await SourcesPublishableAsync(c, tx, storedFrom, ct);
                        storedPublishable = storedFrom.All(id => storedSources.GetValueOrDefault(id));
                    }
                }

                if (DisplayPrecedence.Screenshots(decision, stored, display.Screenshots, sourceId, storedPublishable) is { } shots)
                {
                    await ReplaceScreenshotsAsync(c, tx, appId, sourceId, shots, ct);
                    n.DisplayChanges++;
                }
            }
        }

        foreach (var l in batch)
        {
            ct.ThrowIfCancellationRequested();

            // Looked up again: an earlier listing of this batch may have created the application or the variant.
            var found = await c.QueryFirstOrDefaultAsync<FoundVariant>(new CommandDefinition(
                              FindSql("a.Id AS AppId, v.Id AS VariantId, v.UnlistedOnly AS VariantUnlistedOnly", ""),
                              new { Bundle = l.CanonicalBundleId, l.VariantKey }, tx, cancellationToken: ct))
                          ?? throw new InvalidOperationException("The application of a listing was neither found nor created.");
            var appId = found.AppId;
            // The application this listing is published under: the end of the merge chain (itself when not merged).
            var listedAppId = ApplicationMerges.Resolve(appId, merges) ?? appId;

            // The lookup above already returned the variant when this application owns the key.
            var variantId = found.VariantId;
            // What a new variant gets; a placeholder (Unlisted mode) holds nothing the source states.
            var variantLabel = unlisted ? "" : l.VariantLabel;
            var variantMod = (unlisted ? ModificationType.Unknown : l.Modification).ToString();
            var variantProv = (!unlisted && authoritative ? ProvenanceState.PublisherClaimed : ProvenanceState.Unverified).ToString();
            if (variantId is null)
            {
                variantId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Variants (ApplicationId, VariantKey, Label, ModificationType, ProvenanceState, CreatedAt, UpdatedAt, UnlistedOnly)
                    VALUES (@appId, @VariantKey, @Label, @Mod, @Prov, @now, @now, @unlisted);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    appId,
                    l.VariantKey,
                    Label = variantLabel,
                    Mod = variantMod,
                    Prov = variantProv,
                    now,
                    unlisted,
                }, tx, cancellationToken: ct));
                n.NewVariants++;
            }
            else if (unlisted)
            {
                // An existing variant is never changed by an unlisted source.
            }
            else if (found.VariantUnlistedOnly == true)
            {
                // A placeholder an unlisted source created: adopted as if this source created the variant now.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Variants SET Label = @Label, ModificationType = @Mod, ProvenanceState = @Prov, CreatedAt = @now, UpdatedAt = @now, UnlistedOnly = 0
                    WHERE Id = @variantId AND UnlistedOnly = 1
                    """, new { Label = variantLabel, Mod = variantMod, Prov = variantProv, now, variantId }, tx, cancellationToken: ct));
                n.NewVariants++;
            }
            else if (l.Modification != ModificationType.Unknown)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Variants SET ModificationType = @Mod, UpdatedAt = @now WHERE Id = @variantId AND ModificationType = 'Unknown'",
                    new { Mod = l.Modification.ToString(), now, variantId }, tx, cancellationToken: ct));
            }

            // What an unlisted source states about the listing, kept with its own rows for its private feed.
            if (unlisted) await UpsertListingMetadataAsync(c, tx, sourceId, variantId.Value, l, now, ct);

            DateTime? latestRelease = null;
            var anyNew = false;
            var releaseLowered = false;
            foreach (var v in l.Versions)
            {
                var incoming = VersionMetadata.Of(v, now);
                var existing = await c.QueryFirstOrDefaultAsync<VersionRow>(new CommandDefinition(
                    "SELECT Id, ReleaseDate, MinOS, Changelog, UnlistedOnly FROM Versions WHERE VariantId = @variantId AND VersionRaw = @VersionRaw AND BuildRaw = @BuildRaw",
                    new { variantId, v.VersionRaw, v.BuildRaw }, tx, cancellationToken: ct));
                long? versionId = existing?.Id;
                // A placeholder version (Unlisted mode) has no date, minimum OS, changelog or metadata hash.
                var effectiveRelease = unlisted ? null : incoming.ReleaseDate;
                if (existing is null)
                {
                    versionId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO Versions (VariantId, VersionRaw, BuildRaw, ReleaseDate, MinOS, Changelog, MetadataHash, FirstSeenAt, LastSeenAt, UnlistedOnly)
                        VALUES (@variantId, @VersionRaw, @BuildRaw, @ReleaseDate, @MinOS, @Changelog, @MetadataHash, @now, @now, @unlisted);
                        SELECT LAST_INSERT_ID();
                        """, new
                    {
                        variantId,
                        v.VersionRaw,
                        v.BuildRaw,
                        ReleaseDate = effectiveRelease,
                        MinOS = unlisted ? null : incoming.MinOS,
                        Changelog = unlisted ? null : incoming.Changelog,
                        MetadataHash = unlisted ? null : v.MetadataHash,
                        now,
                        unlisted,
                    }, tx, cancellationToken: ct));
                    n.NewVersions++;
                    anyNew = true;
                }
                else if (unlisted)
                {
                    // An existing version is never changed by an unlisted source; LastSeenAt is read by nothing public.
                    await c.ExecuteAsync(new CommandDefinition(
                        "UPDATE Versions SET LastSeenAt = @now WHERE Id = @versionId", new { now, versionId }, tx, cancellationToken: ct));
                }
                else if (existing.UnlistedOnly)
                {
                    // A placeholder an unlisted source created: adopted as if this source created the version now (no merge
                    // with what is stored: a placeholder holds nothing).
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE Versions SET ReleaseDate = @ReleaseDate, MinOS = @MinOS, Changelog = @Changelog, MetadataHash = @MetadataHash,
                          FirstSeenAt = @now, LastSeenAt = @now, UnlistedOnly = 0
                        WHERE Id = @versionId AND UnlistedOnly = 1
                        """, new { incoming.ReleaseDate, incoming.MinOS, incoming.Changelog, v.MetadataHash, now, versionId }, tx, cancellationToken: ct));
                    n.NewVersions++;
                    anyNew = true;
                }
                else
                {
                    // Unknown fields are filled by any source; a known value is corrected only by the version's authority
                    // (its only current source, or the application's display provider: Replace, so a provider that lost
                    // the right to publish while a publishable source lists the application is not one), so two sources
                    // that disagree never flip it back and forth. For a publishable source only publishable co-listers
                    // count: a value a quarantined, blocked or unpermitted source stated first never outlives the
                    // correction of the version's only publishable source. The other sources are asked about only when a
                    // correction is offered.
                    var stored = existing.Metadata;
                    var after = VersionMetadata.Merge(stored, incoming, correct: false);
                    if (VersionMetadata.Merge(stored, incoming, correct: true) is var corrected && corrected != after
                        && (displayMode[appId] == DisplayMode.Replace || !await OtherSourceListsAsync(c, tx, existing.Id, sourceId, publishable, ct)))
                        after = corrected;
                    if (after == stored)
                        await c.ExecuteAsync(new CommandDefinition(
                            "UPDATE Versions SET LastSeenAt = @now WHERE Id = @versionId", new { now, versionId }, tx, cancellationToken: ct));
                    else
                    {
                        await c.ExecuteAsync(new CommandDefinition("""
                            UPDATE Versions SET LastSeenAt = @now, ReleaseDate = @ReleaseDate, MinOS = @MinOS, Changelog = @Changelog
                            WHERE Id = @versionId
                            """, new { now, after.ReleaseDate, after.MinOS, after.Changelog, versionId }, tx, cancellationToken: ct));
                        n.MetadataChanges++;
                        if (stored.ReleaseDate is { } was && (after.ReleaseDate is null || after.ReleaseDate < was)) releaseLowered = true;
                    }

                    effectiveRelease = after.ReleaseDate;
                }

                seenVersions.Add(versionId.Value);
                // The release date the catalog keeps for the version, not the one a source that may not correct it states.
                if (effectiveRelease is { } rd && (latestRelease is null || rd > latestRelease)) latestRelease = rd;

                // Moderation first: a recorded takedown/exclusion covering this row wins over the default and over
                // the PendingReview/Absent promotion; TakenDown is never downgraded to Excluded. The state before is
                // read only to tell whether this observation changes what is published; the upsert below decides
                // atomically against the row as it is then.
                var ext = l.ExternalEntryId ?? string.Empty;
                var imposed = moderation.Imposed(appId, variantId.Value, versionId.Value);
                var before = await c.QueryFirstOrDefaultAsync<ProvenanceRow>(new CommandDefinition(
                    "SELECT Eligibility, AbsentSince FROM VersionSources WHERE VersionId = @versionId AND SourceId = @sourceId AND ExternalEntryId = @ext",
                    new { versionId, sourceId, ext }, tx, cancellationToken: ct));
                if (before is not null
                    && (ObservationEligibility.After(EnumText.Parse<Eligibility>(before.Eligibility), imposed, permitted).ToString() != before.Eligibility
                        || before.AbsentSince is not null))
                    n.EligibilityChanges++;

                // The Stated* columns: what an unlisted source states about the version (its private feed shows them); NULL
                // for a Listed source, whose statements go to the shared row.
                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO VersionSources (VersionId, SourceId, ExternalEntryId, FirstSeenAt, LastSeenAt, AbsentSince, Eligibility, RawMetadata,
                      StatedReleaseDate, StatedMinOS, StatedChangelog)
                    VALUES (@versionId, @sourceId, @Ext, @now, @now, NULL, @Elig, @Raw, @statedRelease, @statedMinOS, @statedChangelog)
                    ON DUPLICATE KEY UPDATE LastSeenAt = @now, AbsentSince = NULL, RawMetadata = @Raw,
                      StatedReleaseDate = @statedRelease, StatedMinOS = @statedMinOS, StatedChangelog = @statedChangelog,
                      Eligibility = CASE
                        WHEN @imposed = 'TakenDown' THEN 'TakenDown'
                        WHEN @imposed = 'Excluded' AND Eligibility <> 'TakenDown' THEN 'Excluded'
                        WHEN Eligibility IN ('PendingReview','Absent') AND @permitted THEN 'Eligible'
                        WHEN Eligibility = 'Absent' THEN 'PendingReview'
                        ELSE Eligibility END
                    """, new
                {
                    versionId,
                    sourceId,
                    Ext = ext,
                    now,
                    Elig = (imposed ?? defaultEligibility).ToString(),
                    Raw = l.RawJson,
                    permitted,
                    imposed = imposed?.ToString(),
                    statedRelease = unlisted ? incoming.ReleaseDate : null,
                    statedMinOS = unlisted ? incoming.MinOS : null,
                    statedChangelog = unlisted ? incoming.Changelog : null,
                }, tx, cancellationToken: ct));

                var link = await c.QueryFirstOrDefaultAsync<LinkRow>(new CommandDefinition(
                    "SELECT Id, RetiredAt, SizeBytes, Sha256Claimed FROM DownloadLinks WHERE VersionId = @versionId AND SourceId = @sourceId AND UrlHash = @UrlHash",
                    new { versionId, sourceId, UrlHash = v.DownloadUrlHash }, tx, cancellationToken: ct));
                if (link is null)
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO DownloadLinks (VersionId, SourceId, Url, UrlHash, SizeBytes, Sha256Claimed, State, RightsState, NextCheckAt, FirstSeenAt, LastSeenAt)
                        VALUES (@versionId, @sourceId, @Url, @UrlHash, @SizeBytes, @Sha, 'Unknown', 'Unknown', @now, @now, @now)
                        """, new
                    {
                        versionId,
                        sourceId,
                        Url = v.DownloadUrl,
                        UrlHash = v.DownloadUrlHash,
                        v.SizeBytes,
                        Sha = v.Sha256Claimed,
                        now,
                    }, tx, cancellationToken: ct));
                    n.NewLinks++;
                    anyNew = true;
                }
                else
                {
                    // Listed again: a link retired by an earlier observation is published again. A size or claimed hash
                    // the source now states replaces the stored one (they are this source's own claims for this URL).
                    var size = v.SizeBytes ?? link.SizeBytes;
                    var sha = v.Sha256Claimed ?? link.Sha256Claimed;
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE DownloadLinks SET LastSeenAt = @now, RetiredAt = NULL, SizeBytes = @size, Sha256Claimed = @sha
                        WHERE Id = @Id
                        """, new { now, size, sha, link.Id }, tx, cancellationToken: ct));
                    if (link.RetiredAt is not null) n.LinksRestored++;
                    if (size != link.SizeBytes || !string.Equals(sha, link.Sha256Claimed, StringComparison.Ordinal)) n.LinkChanges++;
                }
            }

            // A corrected (earlier) release date: the application's latest release date is recomputed from its versions,
            // since the update below only ever moves it forward.
            if (releaseLowered && !unlisted)
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications a SET LatestReleaseDate = (
                      SELECT MAX(ver.ReleaseDate) FROM Versions ver JOIN Variants v ON v.Id = ver.VariantId WHERE v.ApplicationId = a.Id)
                    WHERE a.Id = @appId
                    """, new { appId }, tx, cancellationToken: ct));

            // An unlisted source never moves an application's freshness (its own or a merge target's).
            if (!unlisted && (anyNew || latestRelease is not null))
            {
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET
                      LatestReleaseDate = CASE WHEN @latest IS NOT NULL AND (LatestReleaseDate IS NULL OR @latest > LatestReleaseDate) THEN @latest ELSE LatestReleaseDate END,
                      UpdatedAt = CASE WHEN @anyNew THEN @now ELSE UpdatedAt END
                    WHERE Id = @appId AND (@anyNew OR (@latest IS NOT NULL AND (LatestReleaseDate IS NULL OR @latest > LatestReleaseDate)))
                    """, new { latest = latestRelease, anyNew, now, appId }, tx, cancellationToken: ct));

                // Freshness also moves the merge target, which is the application these listings are published under.
                // Applied at the end of the batch in id order: the target belongs to another bundle id.
                if (listedAppId != appId)
                {
                    var (prevLatest, prevNew) = mergeTargets.TryGetValue(listedAppId, out var t) ? t : ((DateTime?)null, false);
                    mergeTargets[listedAppId] = (Max(prevLatest, latestRelease), prevNew || anyNew);
                }
            }

            // Tags are recorded per source whatever the display mode; ApplicationTagSync decides which are published.
            // An unlisted source states no tags (tagIds is empty for it): the empty set removes those it stated before.
            var appTags = tagsByApp.TryGetValue(appId, out var set) ? set : tagsByApp[appId] = [];
            if (!unlisted)
                foreach (var tag in l.Tags)
                    if (TagSlug(tag) is { } slug && tagIds.TryGetValue(slug, out var tagId))
                        appTags.Add(tagId);
        }

        // In application id order: the union of this source's listings of each application replaces what it stated before.
        foreach (var (appId, appTags) in tagsByApp)
            n.TagChanges += await ApplicationTagSync.ApplyAsync(c, tx, appId, sourceId, publishable, appTags, ct);

        // Links this source no longer lists for a version it still lists: retired, never published again until the
        // source lists them again. Links of versions the source stopped listing altogether keep the grace period of
        // their VersionSources row (absent marking), so they are not touched here.
        foreach (var chunk in seenVersions.Order().Chunk(500))
            n.LinksRetired += await c.ExecuteAsync(new CommandDefinition("""
                UPDATE DownloadLinks SET RetiredAt = @now
                WHERE SourceId = @sourceId AND VersionId IN @chunk AND LastSeenAt < @now AND RetiredAt IS NULL
                """, new { sourceId, chunk, now }, tx, cancellationToken: ct));

        foreach (var (targetId, (latest, anyNew)) in mergeTargets)
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE Applications SET
                  LatestReleaseDate = CASE WHEN @latest IS NOT NULL AND (LatestReleaseDate IS NULL OR @latest > LatestReleaseDate) THEN @latest ELSE LatestReleaseDate END,
                  UpdatedAt = CASE WHEN @anyNew THEN @now ELSE UpdatedAt END
                WHERE Id = @targetId AND (@anyNew OR (@latest IS NOT NULL AND (LatestReleaseDate IS NULL OR @latest > LatestReleaseDate)))
                """, new { latest, anyNew, now, targetId }, tx, cancellationToken: ct));

        // Last statement before the commit, so the hot CatalogState row is locked only for an instant.
        if (n.Changed) await BumpRevisionAsync(c, tx, now, ct);
        return n;
    }

    /// <summary>
    /// For an Unlisted observer: when it supplied one of the application's tracked display fields (subtitle, description,
    /// icon, developer, category) under another, publishable provider, the stored display without the values whose own
    /// source is not publishable now (<see cref="DisplayPrecedence.Withhold"/>, the rule of every observation and of
    /// <see cref="SourcePublicationSweep"/>). True when it changed something. Nothing else of the display changes.
    /// </summary>
    private static async Task<bool> WithholdOwnFieldsAsync(MySqlConnection c, MySqlTransaction tx, FoundApp found, long sourceId, CancellationToken ct)
    {
        var current = found.Current;
        var fieldSuppliers = DisplayPrecedence.FieldSuppliers(current);
        if (!found.ProviderPublishable || !fieldSuppliers.Contains(sourceId)) return false;
        var suppliers = await SourcesPublishableAsync(c, tx, fieldSuppliers, ct);
        var kept = DisplayPrecedence.Withhold(current, true, id => id == current.DisplaySourceId || suppliers.GetValueOrDefault(id));
        if (kept == current) return false;
        await WriteTrackedFieldsAsync(c, tx, found.AppId, kept, ct);
        return true;
    }

    /// <summary>Writes the tracked display fields of <paramref name="display"/> (subtitle, description, icon, developer,
    /// category and the source of each) to application <paramref name="appId"/>; name and provider are left alone.</summary>
    internal static Task WriteTrackedFieldsAsync(MySqlConnection c, MySqlTransaction tx, long appId, AppDisplay display, CancellationToken ct) =>
        c.ExecuteAsync(new CommandDefinition("""
            UPDATE Applications SET Subtitle = @Subtitle, Description = @Description, IconUrl = @IconUrl, DeveloperId = @DeveloperId,
              Category = @Category, SubtitleSourceId = @SubtitleSourceId, DescriptionSourceId = @DescriptionSourceId,
              IconSourceId = @IconSourceId, DeveloperSourceId = @DeveloperSourceId, CategorySourceId = @CategorySourceId
            WHERE Id = @appId
            """, new
        {
            display.Subtitle,
            display.Description,
            display.IconUrl,
            display.DeveloperId,
            Category = display.Category.ToString(),
            display.SubtitleSourceId,
            display.DescriptionSourceId,
            display.IconSourceId,
            display.DeveloperSourceId,
            display.CategorySourceId,
            appId,
        }, tx, cancellationToken: ct));

    private static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>The application lookup by bundle id, merged applications included (a merge moves nothing, so
    /// re-creating the merged one would duplicate its variants). When admins split one bundle id into several
    /// applications, the one that already owns this variant key wins; then one that is not merged away; then the
    /// oldest.</summary>
    private static string FindSql(string columns, string joins) => $"""
        SELECT {columns}
        FROM Applications a
        LEFT JOIN Variants v ON v.ApplicationId = a.Id AND v.VariantKey = @VariantKey
        {joins}
        WHERE a.CanonicalBundleId = @Bundle
        ORDER BY (v.Id IS NOT NULL) DESC, (a.MergedIntoId IS NULL) DESC, a.Id
        LIMIT 1
        """;

    private const string DisplayColumns = """
        a.Name, a.Subtitle, a.Description, a.IconUrl, a.DeveloperId, a.Category, a.CategoryLocked, a.UnlistedOnly,
        a.DisplaySourceId, a.SubtitleSourceId, a.DescriptionSourceId, a.IconSourceId, a.DeveloperSourceId, a.CategorySourceId,
        ds.Status AS DisplayStatus, ds.TrustState AS DisplayTrust, ds.RightsState AS DisplayRights, ds.Visibility AS DisplayVisibility
        """;

    private static readonly string FindAppSql = FindSql($"a.Id AS AppId, v.Id AS VariantId, {DisplayColumns}", "LEFT JOIN Sources ds ON ds.Id = a.DisplaySourceId");

    /// <summary>One application's display metadata with its provider's state, by <c>@appId</c>.</summary>
    internal static readonly string AppDisplaySql =
        $"SELECT a.Id AS AppId, {DisplayColumns} FROM Applications a LEFT JOIN Sources ds ON ds.Id = a.DisplaySourceId WHERE a.Id = @appId";

    private static Task<FoundApp?> FindAppAsync(MySqlConnection c, MySqlTransaction tx, NormalizedListing l, CancellationToken ct) =>
        c.QueryFirstOrDefaultAsync<FoundApp>(new CommandDefinition(FindAppSql, new { Bundle = l.CanonicalBundleId, l.VariantKey }, tx,
            cancellationToken: ct));

    private static readonly string[] PublishingStatuses = Enum.GetValues<SourceStatus>()
        .Where(st => PublicationPolicy.SourceIsPublishable(st, TrustState.Unreviewed, RightsState.Permitted, SourceVisibility.Listed))
        .Select(st => st.ToString()).ToArray();

    private static readonly string[] PublishingTrusts = Enum.GetValues<TrustState>()
        .Where(t => PublicationPolicy.SourceIsPublishable(SourceStatus.Active, t, RightsState.Permitted, SourceVisibility.Listed))
        .Select(t => t.ToString()).ToArray();

    /// <summary>The visibility a source must have to count in <see cref="PublishableListingExistsAsync"/> and
    /// <see cref="OtherSourceListsAsync"/>: an Unlisted source never does.</summary>
    private const string ListedVisibility = nameof(SourceVisibility.Listed);

    /// <summary>A publishable (so Listed) source currently lists a version of the application (not absent).</summary>
    private static async Task<bool> PublishableListingExistsAsync(MySqlConnection c, MySqlTransaction tx, long appId, CancellationToken ct) =>
        await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT EXISTS (
              SELECT 1 FROM Variants v
              JOIN Versions ver ON ver.VariantId = v.Id
              JOIN VersionSources vs ON vs.VersionId = ver.Id
              JOIN Sources s ON s.Id = vs.SourceId
              WHERE v.ApplicationId = @appId AND vs.AbsentSince IS NULL
                AND s.Status IN @statuses AND s.TrustState IN @trusts AND s.RightsState = @permitted AND s.Visibility = @listed)
            """, new { appId, statuses = PublishingStatuses, trusts = PublishingTrusts, permitted = nameof(RightsState.Permitted), listed = ListedVisibility },
            tx, cancellationToken: ct)) == 1;

    /// <summary>Whether each of <paramref name="ids"/> is publishable now; a deleted source is absent from the result
    /// (read as not publishable).</summary>
    internal static async Task<IReadOnlyDictionary<long, bool>> SourcesPublishableAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<long> ids,
        CancellationToken ct)
    {
        if (ids.Count == 0) return new Dictionary<long, bool>();
        // Visibility is the last column: Dapper fills a value tuple by position.
        var rows = await c.QueryAsync<(long Id, string Status, string TrustState, string RightsState, string? Visibility)>(new CommandDefinition(
            "SELECT Id, Status, TrustState, RightsState, Visibility FROM Sources WHERE Id IN @ids", new { ids }, tx, cancellationToken: ct));
        return rows.ToDictionary(r => r.Id, r => PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(r.Status),
            EnumText.Parse<TrustState>(r.TrustState), EnumText.Parse<RightsState>(r.RightsState), SourceVisibilityText.Parse(r.Visibility)));
    }

    /// <summary>Another Listed source lists the version now (not absent); with <paramref name="publishableOnly"/>, another
    /// source that is publishable now. An Unlisted co-lister never counts, so it never changes which source may correct a
    /// value.</summary>
    private static async Task<bool> OtherSourceListsAsync(MySqlConnection c, MySqlTransaction tx, long versionId, long sourceId, bool publishableOnly,
        CancellationToken ct) =>
        await c.ExecuteScalarAsync<int>(new CommandDefinition("""
            SELECT EXISTS (
              SELECT 1 FROM VersionSources vs
              JOIN Sources s ON s.Id = vs.SourceId
              WHERE vs.VersionId = @versionId AND vs.SourceId <> @sourceId AND vs.AbsentSince IS NULL
                AND s.Visibility = @listed
                AND (NOT @publishableOnly OR (s.Status IN @statuses AND s.TrustState IN @trusts AND s.RightsState = @permitted)))
            """, new
        {
            versionId,
            sourceId,
            publishableOnly,
            statuses = PublishingStatuses,
            trusts = PublishingTrusts,
            permitted = nameof(RightsState.Permitted),
            listed = ListedVisibility,
        }, tx, cancellationToken: ct)) == 1;

    private static string? TagSlug(string tag)
    {
        var slug = TextNormalizer.NameKey(tag);
        if (slug.Length == 0) return null;
        return slug.Length > 64 ? slug[..64] : slug;
    }

    /// <summary><paramref name="text"/> cut to <paramref name="max"/> characters (never inside a surrogate pair).</summary>
    private static string? Cap(string? text, int max)
    {
        if (text is null || text.Length <= max) return text;
        var cut = char.IsHighSurrogate(text[max - 1]) ? max - 1 : max;
        return text[..cut];
    }

    /// <summary>
    /// Records what an unlisted source states about one listing (<c>SourceListingMetadata</c>, per source and variant),
    /// values cut to the column sizes (a URL too long for its column is dropped, not cut). Written only when something
    /// differs from what is stored, so applying the same observation again changes nothing. Not a catalog change: only
    /// the source's private feed reads it.
    /// </summary>
    private static async Task UpsertListingMetadataAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, long variantId, NormalizedListing l,
        DateTime now, CancellationToken ct)
    {
        var stated = new ListingMetadataRow
        {
            Name = Cap(l.Name, 200)!,
            VariantLabel = Cap(l.VariantLabel, 200)!,
            Developer = Cap(l.Developer, 200),
            Subtitle = Cap(l.Subtitle, 300),
            Description = Cap(l.Description, MaxStatedDescription),
            IconUrl = l.IconUrl is { Length: <= 2048 } icon ? icon : null,
            Category = l.Category.ToString(),
            ModificationType = l.Modification.ToString(),
            ScreenshotsJson = l.Screenshots.Count > 0 ? JsonSerializer.Serialize(l.Screenshots) : null,
            TagsJson = l.Tags.Count > 0 ? JsonSerializer.Serialize(l.Tags) : null,
        };
        var stored = await c.QuerySingleOrDefaultAsync<ListingMetadataRow>(new CommandDefinition("""
            SELECT Name, VariantLabel, Developer, Subtitle, Description, IconUrl, Category, ModificationType, ScreenshotsJson, TagsJson
            FROM SourceListingMetadata WHERE SourceId = @sourceId AND VariantId = @variantId
            """, new { sourceId, variantId }, tx, cancellationToken: ct));
        if (stored is not null && stored.SameAs(stated)) return;
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO SourceListingMetadata (SourceId, VariantId, Name, VariantLabel, Developer, Subtitle, Description, IconUrl, Category,
              ModificationType, ScreenshotsJson, TagsJson, UpdatedAt)
            VALUES (@sourceId, @variantId, @Name, @VariantLabel, @Developer, @Subtitle, @Description, @IconUrl, @Category,
              @ModificationType, CAST(@ScreenshotsJson AS JSON), CAST(@TagsJson AS JSON), @now)
            ON DUPLICATE KEY UPDATE Name = @Name, VariantLabel = @VariantLabel, Developer = @Developer, Subtitle = @Subtitle,
              Description = @Description, IconUrl = @IconUrl, Category = @Category, ModificationType = @ModificationType,
              ScreenshotsJson = CAST(@ScreenshotsJson AS JSON), TagsJson = CAST(@TagsJson AS JSON), UpdatedAt = @now
            """, new
        {
            sourceId,
            variantId,
            stated.Name,
            stated.VariantLabel,
            stated.Developer,
            stated.Subtitle,
            stated.Description,
            stated.IconUrl,
            stated.Category,
            stated.ModificationType,
            stated.ScreenshotsJson,
            stated.TagsJson,
            now,
        }, tx, cancellationToken: ct));
    }

    /// <summary>Characters of a stated description: a TEXT column holds 65,535 bytes, at most 4 per character.</summary>
    private const int MaxStatedDescription = 16_000;

    internal static async Task BumpRevisionAsync(MySqlConnection c, MySqlTransaction tx, DateTime now, CancellationToken ct) =>
        await c.ExecuteAsync(new CommandDefinition("""
            UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, @now), UpdatedAt = @now WHERE Id = 1
            """, new { now }, tx, cancellationToken: ct));

    private static async Task ReplaceScreenshotsAsync(MySqlConnection c, MySqlTransaction tx, long appId, long sourceId, IReadOnlyList<string> shots,
        CancellationToken ct)
    {
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM Screenshots WHERE ApplicationId = @appId", new { appId }, tx, cancellationToken: ct));
        var order = 0;
        foreach (var shot in shots)
            await c.ExecuteAsync(new CommandDefinition(
                "INSERT INTO Screenshots (ApplicationId, Url, SortOrder, SourceId) VALUES (@appId, @shot, @order, @sourceId)",
                new { appId, shot, order = order++, sourceId }, tx, cancellationToken: ct));
    }

    /// <summary>Makes sure every bundle id of the batch has its lock row. Autocommit, one short statement per new
    /// bundle id; existing rows are found with a plain (non-locking) read first.</summary>
    internal static async Task EnsureBundleLockRowsAsync(MySqlConnection c, IReadOnlyList<string> bundles, CancellationToken ct)
    {
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in bundles.Chunk(500))
            existing.UnionWith(await c.QueryAsync<string>(new CommandDefinition(
                "SELECT CanonicalBundleId FROM ApplicationBundleLocks WHERE CanonicalBundleId IN @chunk", new { chunk }, cancellationToken: ct)));
        foreach (var bundle in bundles.Where(b => !existing.Contains(b)))
            await c.ExecuteAsync(new CommandDefinition(
                "INSERT IGNORE INTO ApplicationBundleLocks (CanonicalBundleId) VALUES (@bundle)", new { bundle }, cancellationToken: ct));
    }

    /// <summary>
    /// The developer and tag ids of a batch, in a short transaction of its own (not the batch's: no lock on a shared
    /// developer or tag row is held for the length of a batch) that first reads the source's row FOR SHARE. Only a Listed
    /// row resolves them (Resolved true), creating missing Developers and Tags rows; for any other row nothing is created
    /// (the design's "an unlisted source creates no Developers and no Tags rows"). An admin change of the visibility
    /// (FOR UPDATE of the same row) either commits first, and is seen, or waits until these rows are committed, which were
    /// then stated by a source that was Listed when they were created.
    /// </summary>
    private static Task<(bool Resolved, IReadOnlyDictionary<string, long> Developers, IReadOnlyDictionary<string, int> Tags)> DimensionsAsync(
        MySqlConnection c, long sourceId, IReadOnlyList<NormalizedListing> batch, DateTime now, CancellationToken ct) =>
        InTransactionAsync<(bool, IReadOnlyDictionary<string, long>, IReadOnlyDictionary<string, int>)>(c, async tx =>
        {
            var visibility = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT Visibility FROM Sources WHERE Id = @sourceId FOR SHARE", new { sourceId }, tx, cancellationToken: ct));
            if (SourceVisibilityText.Parse(visibility) != SourceVisibility.Listed) return (false, NoDevelopers, NoTags);
            return (true, await DevelopersAsync(c, tx, batch, now, ct), await TagsAsync(c, tx, batch, ct));
        }, ct);

    /// <summary>Developer ids by developer key, creating missing developers, in key order (see <see cref="DimensionsAsync"/>).</summary>
    private static async Task<IReadOnlyDictionary<string, long>> DevelopersAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<NormalizedListing> batch,
        DateTime now, CancellationToken ct)
    {
        var wanted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in batch)
            if (l.Developer is not null && l.DeveloperKey is { Length: > 0 } key)
                wanted.TryAdd(key, l.Developer);
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        if (wanted.Count == 0) return ids;

        var found = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in wanted.Keys.Chunk(500))
            foreach (var (id, key) in await c.QueryAsync<(long, string)>(new CommandDefinition(
                         "SELECT Id, NameKey FROM Developers WHERE NameKey IN @chunk", new { chunk }, tx, cancellationToken: ct)))
                found.TryAdd(key, id);

        foreach (var (key, name) in wanted)
            ids[key] = found.TryGetValue(key, out var id)
                ? id
                : await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Developers (Name, NameKey, CreatedAt) VALUES (@name, @key, @now)
                    ON DUPLICATE KEY UPDATE Id = LAST_INSERT_ID(Id);
                    SELECT LAST_INSERT_ID();
                    """, new { name, key, now }, tx, cancellationToken: ct));
        return ids;
    }

    /// <summary>Tag ids by slug, creating missing tags, in slug order (see <see cref="DimensionsAsync"/>).</summary>
    private static async Task<IReadOnlyDictionary<string, int>> TagsAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<NormalizedListing> batch,
        CancellationToken ct)
    {
        var wanted = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var l in batch)
            foreach (var tag in l.Tags)
                if (TagSlug(tag) is { } slug)
                    wanted.TryAdd(slug, tag);
        var ids = new Dictionary<string, int>(StringComparer.Ordinal);
        if (wanted.Count == 0) return ids;

        var found = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var chunk in wanted.Keys.Chunk(500))
            foreach (var (id, slug) in await c.QueryAsync<(int, string)>(new CommandDefinition(
                         "SELECT Id, Slug FROM Tags WHERE Slug IN @chunk", new { chunk }, tx, cancellationToken: ct)))
                found.TryAdd(slug, id);

        foreach (var (slug, tag) in wanted)
            ids[slug] = found.TryGetValue(slug, out var id)
                ? id
                : await c.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT INTO Tags (Slug, Name) VALUES (@slug, @tag) ON DUPLICATE KEY UPDATE Id = LAST_INSERT_ID(Id);
                    SELECT LAST_INSERT_ID();
                    """, new { slug, tag }, tx, cancellationToken: ct));
        return ids;
    }

    /// <summary>Runs <paramref name="work"/> in a READ COMMITTED transaction on <paramref name="c"/>, retrying the whole
    /// transaction when MySQL reports a deadlock or a lock wait timeout (the work must be idempotent per attempt).</summary>
    internal static async Task<T> InTransactionAsync<T>(MySqlConnection c, Func<MySqlTransaction, Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            await using var tx = await c.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            try
            {
                var result = await work(tx);
                await tx.CommitAsync(ct);
                return result;
            }
            catch (MySqlException ex) when (IsLockConflict(ex) && attempt < MaxAttempts)
            {
                await RollbackAsync(tx);
                await Task.Delay(TimeSpan.FromMilliseconds(50 * attempt * attempt + Random.Shared.Next(50)), ct);
            }
            catch
            {
                await RollbackAsync(tx);
                throw;
            }
        }
    }

    /// <summary>A deadlock (1213) or a lock wait timeout (1205): the transaction can be retried as a whole.</summary>
    public static bool IsLockConflict(MySqlException ex) => ex.ErrorCode is MySqlErrorCode.LockDeadlock or MySqlErrorCode.LockWaitTimeout;

    private static async Task RollbackAsync(MySqlTransaction tx)
    {
        try
        {
            await tx.RollbackAsync(CancellationToken.None);
        }
        catch (MySqlException)
        {
            // The server already ended the transaction (a deadlock rolls it back) or the connection broke; the original
            // exception is what matters.
        }
        catch (InvalidOperationException)
        {
            // The transaction was already completed.
        }
    }

    private sealed class Counters
    {
        public int NewApps, NewVariants, NewVersions, NewLinks, EligibilityChanges, LinksRetired, LinksRestored, DisplayChanges;
        public int MetadataChanges, LinkChanges, TagChanges;

        public bool Changed => NewApps + NewVariants + NewVersions + NewLinks + EligibilityChanges + LinksRetired + LinksRestored + DisplayChanges
            + MetadataChanges + LinkChanges + TagChanges > 0;

        public void Add(Counters o)
        {
            NewApps += o.NewApps;
            NewVariants += o.NewVariants;
            NewVersions += o.NewVersions;
            NewLinks += o.NewLinks;
            EligibilityChanges += o.EligibilityChanges;
            LinksRetired += o.LinksRetired;
            LinksRestored += o.LinksRestored;
            DisplayChanges += o.DisplayChanges;
            MetadataChanges += o.MetadataChanges;
            LinkChanges += o.LinkChanges;
            TagChanges += o.TagChanges;
        }
    }

    private sealed class SourceStateRow
    {
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";
        public string? Visibility { get; set; }

        /// <summary>Anything but Listed (a missing or unknown value included) is Unlisted: fail closed.</summary>
        public bool Unlisted => SourceVisibilityText.Parse(Visibility) != SourceVisibility.Listed;

        public bool IsPublishable => PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(Status),
            EnumText.Parse<TrustState>(TrustState), EnumText.Parse<RightsState>(RightsState), SourceVisibilityText.Parse(Visibility));
    }

    internal sealed class FoundApp
    {
        public long AppId { get; set; }
        public long? VariantId { get; set; }
        public string Name { get; set; } = "";
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public long? DeveloperId { get; set; }
        public string Category { get; set; } = "";
        public bool CategoryLocked { get; set; }
        /// <summary>A placeholder an unlisted source created (Applications.UnlistedOnly).</summary>
        public bool UnlistedOnly { get; set; }
        public long? DisplaySourceId { get; set; }
        public long? SubtitleSourceId { get; set; }
        public long? DescriptionSourceId { get; set; }
        public long? IconSourceId { get; set; }
        public long? DeveloperSourceId { get; set; }
        public long? CategorySourceId { get; set; }
        public string? DisplayStatus { get; set; }
        public string? DisplayTrust { get; set; }
        public string? DisplayRights { get; set; }
        public string? DisplayVisibility { get; set; }

        public AppDisplay Current => new(Name, Subtitle, Description, IconUrl, DeveloperId, EnumText.Parse<AppCategory>(Category), CategoryLocked,
            DisplaySourceId, SubtitleSourceId, DescriptionSourceId, IconSourceId, DeveloperSourceId, CategorySourceId);

        /// <summary>The recorded provider exists and is publishable now (a deleted source is not, nor an Unlisted one).</summary>
        public bool ProviderPublishable => DisplaySourceId is not null && DisplayStatus is not null
            && PublicationPolicy.SourceIsPublishable(EnumText.Parse<SourceStatus>(DisplayStatus), EnumText.Parse<TrustState>(DisplayTrust),
                EnumText.Parse<RightsState>(DisplayRights), SourceVisibilityText.Parse(DisplayVisibility));

        public bool ProviderAuthoritative => DisplayTrust is not null && EnumText.Parse<TrustState>(DisplayTrust) == TrustState.PublisherVerified;
    }

    private sealed class FoundVariant
    {
        public long AppId { get; set; }
        public long? VariantId { get; set; }
        /// <summary>The variant is a placeholder an unlisted source created; null when there is no variant.</summary>
        public bool? VariantUnlistedOnly { get; set; }
    }

    private sealed class ListingMetadataRow
    {
        public string Name { get; set; } = "";
        public string VariantLabel { get; set; } = "";
        public string? Developer { get; set; }
        public string? Subtitle { get; set; }
        public string? Description { get; set; }
        public string? IconUrl { get; set; }
        public string Category { get; set; } = "";
        public string ModificationType { get; set; } = "";
        public string? ScreenshotsJson { get; set; }
        public string? TagsJson { get; set; }

        /// <summary>Text compared ordinally (the column collation ignores case); JSON arrays by their elements (MySQL
        /// rewrites the stored text).</summary>
        public bool SameAs(ListingMetadataRow o) =>
            string.Equals(Name, o.Name, StringComparison.Ordinal) && string.Equals(VariantLabel, o.VariantLabel, StringComparison.Ordinal)
            && string.Equals(Developer, o.Developer, StringComparison.Ordinal) && string.Equals(Subtitle, o.Subtitle, StringComparison.Ordinal)
            && string.Equals(Description, o.Description, StringComparison.Ordinal) && string.Equals(IconUrl, o.IconUrl, StringComparison.Ordinal)
            && string.Equals(Category, o.Category, StringComparison.Ordinal)
            && string.Equals(ModificationType, o.ModificationType, StringComparison.Ordinal)
            && JsonList(ScreenshotsJson).SequenceEqual(JsonList(o.ScreenshotsJson), StringComparer.Ordinal)
            && JsonList(TagsJson).SequenceEqual(JsonList(o.TagsJson), StringComparer.Ordinal)
            && ScreenshotsJson is null == o.ScreenshotsJson is null && TagsJson is null == o.TagsJson is null;

        private static string[] JsonList(string? json)
        {
            if (json is null) return [];
            try
            {
                return JsonSerializer.Deserialize<string[]>(json) ?? [];
            }
            catch (JsonException)
            {
                return ["\u0000invalid"];
            }
        }
    }

    private sealed class ScreenshotRow
    {
        public string Url { get; set; } = "";
        public long? SourceId { get; set; }
    }

    private sealed class ProvenanceRow
    {
        public string Eligibility { get; set; } = "";
        public DateTime? AbsentSince { get; set; }
    }

    private sealed class LinkRow
    {
        public long Id { get; set; }
        public DateTime? RetiredAt { get; set; }
        public long? SizeBytes { get; set; }
        public string? Sha256Claimed { get; set; }
    }

    private sealed class VersionRow
    {
        public long Id { get; set; }
        public DateTime? ReleaseDate { get; set; }
        public string? MinOS { get; set; }
        public string? Changelog { get; set; }
        /// <summary>A placeholder an unlisted source created (Versions.UnlistedOnly).</summary>
        public bool UnlistedOnly { get; set; }

        public VersionMetadata Metadata => new(ReleaseDate is { } d ? DateTime.SpecifyKind(d, DateTimeKind.Utc) : null, MinOS, Changelog);
    }
}

/// <summary>The eligibility a provenance row seen again ends with: the same rule as the writer's upsert, in code.</summary>
public static class ObservationEligibility
{
    public static Eligibility After(Eligibility before, Eligibility? imposed, bool permitted) => (before, imposed) switch
    {
        (_, Eligibility.TakenDown) => Eligibility.TakenDown,
        (not Eligibility.TakenDown, Eligibility.Excluded) => Eligibility.Excluded,
        (Eligibility.PendingReview or Eligibility.Absent, _) when permitted => Eligibility.Eligible,
        (Eligibility.Absent, _) => Eligibility.PendingReview,
        _ => before,
    };
}

/// <summary>An application's stored display metadata and the source that supplied it. <see cref="SubtitleSourceId"/>,
/// <see cref="DescriptionSourceId"/>, <see cref="IconSourceId"/>, <see cref="DeveloperSourceId"/> and
/// <see cref="CategorySourceId"/> name the source of that field when it is not the display provider (a source that filled
/// a gap the provider left); null: the provider (or unknown, for legacy values and values an admin set).</summary>
public sealed record AppDisplay(string Name, string? Subtitle, string? Description, string? IconUrl, long? DeveloperId, AppCategory Category,
    bool CategoryLocked, long? DisplaySourceId, long? SubtitleSourceId = null, long? DescriptionSourceId = null, long? IconSourceId = null,
    long? DeveloperSourceId = null, long? CategorySourceId = null);

/// <summary>The display metadata one observation offers for an application.</summary>
public sealed record DisplayInput(string Name, string? Subtitle, string? Description, string? IconUrl, long? DeveloperId, AppCategory Category,
    IReadOnlyList<string> Screenshots);

/// <summary>How an observation may change an application's display metadata.</summary>
public enum DisplayMode
{
    /// <summary>Not at all: a publishable source supplies it and this source is not publishable.</summary>
    None,
    /// <summary>Only unknown fields, and screenshots when none are stored.</summary>
    Fill,
    /// <summary>This source becomes (or stays) the provider: its values replace the stored ones.</summary>
    Replace,
}

/// <summary>The outcome of <see cref="DisplayPrecedence.Decide"/>. <see cref="KeepOld"/>: on replace, fields this
/// source leaves unknown keep their stored values (they came from this source or from another publishable one);
/// otherwise they are cleared.</summary>
public sealed record DisplayDecision(DisplayMode Mode, bool KeepOld, AppDisplay Display);

/// <summary>
/// Display precedence (spec §8, §10): name, subtitle, description, icon, developer, category and screenshots come from a
/// publishable source (approved, not quarantined/blocked, rights Permitted) whenever one lists the application.
/// <list type="bullet">
/// <item>The recorded provider refreshes its own values.</item>
/// <item>A publishable source replaces a provider that is unknown (NULL), deleted or no longer publishable, dropping that
/// provider's values.</item>
/// <item>Between publishable sources, a publisher-verified one replaces a provider that is not; otherwise the provider
/// stays and the other source only fills unknown fields.</item>
/// <item>A source that is not publishable never changes what a publishable provider supplied, nor anything while a
/// publishable source lists the application.</item>
/// <item>When neither is publishable (nothing of the application can be published from them), the old rule applies:
/// publisher-verified replaces, others fill gaps.</item>
/// </list>
/// A locked category is never changed.
/// <para>Subtitle, description, icon, developer and category carry their own source (<see cref="AppDisplay.SubtitleSourceId"/>
/// etc.). While the display is published (its provider after the decision is publishable), a stored value whose own source
/// is not publishable now (quarantined, blocked, rights revoked, deleted) is dropped, whatever the mode
/// (<see cref="Withhold"/>): a replacing provider does not keep it, a filling source may fill the gap it leaves, and even a
/// source that may change nothing clears it. A source that filled a gap refreshes its own value (and drops it when it no
/// longer states one).</para>
/// </summary>
public static class DisplayPrecedence
{
    /// <param name="publishableListingExists">A publishable source lists the application (consulted only when neither
    /// this source nor the provider is publishable, e.g. a provider recorded before providers were, or one that lost its
    /// rights while the publishable source's document did not change): this source then changes nothing.</param>
    /// <param name="supplierPublishable">Whether a source that filled one of the stored fields (other than this source and
    /// the provider) is publishable now; a deleted source is not. Null: every such source counts as publishable.</param>
    public static DisplayDecision Decide(AppDisplay current, bool providerPublishable, bool providerAuthoritative, DisplayInput incoming, long sourceId,
        bool sourcePublishable, bool sourceAuthoritative, bool publishableListingExists = false, Func<long, bool>? supplierPublishable = null)
    {
        var (mode, keepOld) =
            current.DisplaySourceId == sourceId && (sourcePublishable || !publishableListingExists) ? (DisplayMode.Replace, true)
            : sourcePublishable && !providerPublishable ? (DisplayMode.Replace, false)
            : sourcePublishable ? (sourceAuthoritative && !providerAuthoritative ? (DisplayMode.Replace, true) : (DisplayMode.Fill, true))
            : providerPublishable || publishableListingExists ? (DisplayMode.None, true)
            : sourceAuthoritative ? (DisplayMode.Replace, false)
            : (DisplayMode.Fill, true);

        var providerAfter = mode == DisplayMode.Replace ? sourceId : current.DisplaySourceId;
        var publishedAfter = mode == DisplayMode.Replace ? sourcePublishable : providerPublishable;

        bool Publishable(long id) => id == sourceId ? sourcePublishable
            : id == current.DisplaySourceId ? providerPublishable
            : supplierPublishable?.Invoke(id) ?? true;

        // A value from a source that may not be published now does not stay under a published display.
        var kept = Withhold(current, publishedAfter, Publishable);

        // One tracked field (unknown: its "no value", null or AppCategory.Unknown): its value and the source that supplied
        // it after the decision.
        (T Value, long? Source) Field<T>(T stored, long? storedSource, T offered, T unknown)
        {
            var eq = EqualityComparer<T>.Default;
            bool Known(T value) => !eq.Equals(value, unknown);
            var supplier = Known(stored) ? storedSource ?? current.DisplaySourceId : null;
            return mode switch
            {
                DisplayMode.Replace when Known(offered) => (offered, sourceId),
                DisplayMode.Replace => keepOld && Known(stored) ? (stored, supplier) : (unknown, null),
                // A gap this source filled earlier follows what it states now.
                DisplayMode.Fill when Known(stored) && supplier == sourceId => Known(offered) ? (offered, sourceId) : (unknown, null),
                DisplayMode.Fill => Known(stored) ? (stored, supplier) : Known(offered) ? (offered, sourceId) : (unknown, null),
                _ => Known(stored) ? (stored, supplier) : (unknown, null),
            };
        }

        // Stored as null when the field's source is the provider after the decision.
        long? Own(long? source) => source == providerAfter ? null : source;

        var subtitle = Field(kept.Subtitle, kept.SubtitleSourceId, incoming.Subtitle, null);
        var description = Field(kept.Description, kept.DescriptionSourceId, incoming.Description, null);
        var icon = Field(kept.IconUrl, kept.IconSourceId, incoming.IconUrl, null);
        var developer = Field(kept.DeveloperId, kept.DeveloperSourceId, incoming.DeveloperId, null);
        // A locked category was set by an admin: never changed, never re-attributed.
        var category = kept.CategoryLocked
            ? (Value: kept.Category, Source: kept.CategorySourceId)
            : Field(kept.Category, kept.CategorySourceId, incoming.Category, AppCategory.Unknown);
        var display = kept with
        {
            Name = mode == DisplayMode.Replace ? incoming.Name : kept.Name,
            DisplaySourceId = providerAfter,
            Subtitle = subtitle.Value,
            SubtitleSourceId = Own(subtitle.Source),
            Description = description.Value,
            DescriptionSourceId = Own(description.Source),
            IconUrl = icon.Value,
            IconSourceId = Own(icon.Source),
            DeveloperId = developer.Value,
            DeveloperSourceId = Own(developer.Source),
            Category = category.Value,
            CategorySourceId = kept.CategoryLocked ? category.Source : Own(category.Source),
        };
        return new DisplayDecision(mode, keepOld, display);
    }

    /// <summary>
    /// <paramref name="current"/> without the tracked values (subtitle, description, icon, developer, category) whose own
    /// source is not publishable now, while the display is <paramref name="published"/> (its provider is publishable). A
    /// value without its own source is the provider's. A locked category is kept (an admin set it). Unchanged when the
    /// display is not published: nothing of it is shown then, and the source that takes it over decides.
    /// </summary>
    /// <param name="publishable">Whether a source is publishable now (the provider included); a deleted source is not.</param>
    public static AppDisplay Withhold(AppDisplay current, bool published, Func<long, bool> publishable)
    {
        if (!published) return current;
        bool Drop(bool known, long? own) => known && (own ?? current.DisplaySourceId) is { } s && !publishable(s);
        var d = current;
        if (Drop(d.Subtitle is not null, d.SubtitleSourceId)) d = d with { Subtitle = null, SubtitleSourceId = null };
        if (Drop(d.Description is not null, d.DescriptionSourceId)) d = d with { Description = null, DescriptionSourceId = null };
        if (Drop(d.IconUrl is not null, d.IconSourceId)) d = d with { IconUrl = null, IconSourceId = null };
        if (Drop(d.DeveloperId is not null, d.DeveloperSourceId)) d = d with { DeveloperId = null, DeveloperSourceId = null };
        if (!d.CategoryLocked && Drop(d.Category != AppCategory.Unknown, d.CategorySourceId))
            d = d with { Category = AppCategory.Unknown, CategorySourceId = null };
        return d;
    }

    /// <summary>The sources, other than <paramref name="sourceId"/> and the provider, that supplied a stored tracked field
    /// (subtitle, description, icon, developer, unlocked category): the ones whose publishability <see cref="Decide"/>
    /// needs.</summary>
    public static IReadOnlyList<long> FieldSuppliers(AppDisplay current, long sourceId) =>
        FieldSuppliers(current).Where(s => s != sourceId).ToList();

    /// <summary>Every source, other than the provider, that supplied a stored tracked field: the ones whose publishability
    /// <see cref="Withhold"/> needs besides the provider's.</summary>
    public static IReadOnlyList<long> FieldSuppliers(AppDisplay current) =>
        new[]
            {
                current.Subtitle is null ? null : current.SubtitleSourceId,
                current.Description is null ? null : current.DescriptionSourceId,
                current.IconUrl is null ? null : current.IconSourceId,
                current.DeveloperId is null ? null : current.DeveloperSourceId,
                current.CategoryLocked || current.Category == AppCategory.Unknown ? null : current.CategorySourceId,
            }
            .Where(id => id is { } s && s != current.DisplaySourceId).Select(id => id!.Value).Distinct().Order().ToList();

    /// <summary>The screenshot set to store after <paramref name="decision"/>, or null to leave the stored set as it
    /// is. One set per application, tagged with the source that supplied it. <paramref name="storedPublishable"/> is false
    /// when the stored set came from a source that is not publishable now (Unlisted, quarantined, rights revoked): it is
    /// never shown, so a filling source treats it as no set and replaces it.</summary>
    public static IReadOnlyList<string>? Screenshots(DisplayDecision decision, IReadOnlyList<(string Url, long? SourceId)> stored,
        IReadOnlyList<string> incoming, long sourceId, bool storedPublishable = true)
    {
        IReadOnlyList<string>? wanted = decision.Mode switch
        {
            DisplayMode.Replace when incoming.Count > 0 => incoming,
            // A replacing source without screenshots drops a set it may not keep (from a provider that lost the right).
            DisplayMode.Replace when !decision.KeepOld => [],
            DisplayMode.Fill when (stored.Count == 0 || !storedPublishable) && incoming.Count > 0 => incoming,
            _ => null,
        };
        if (wanted is null) return null;
        var same = stored.Count == wanted.Count
                   && stored.Select(s => s.Url).SequenceEqual(wanted, StringComparer.Ordinal)
                   && stored.All(s => s.SourceId == sourceId);
        return same ? null : wanted;
    }
}

/// <summary>
/// Replays recorded moderation actions (spec §10) to decide the eligibility a provenance row must have. The actions
/// are the standing ones of <c>AdminCatalogService.ModerateAsync</c> whose scope covers the row: exclusions and takedowns
/// not reversed, and every include, in the order they were taken; each has the effect it had on the rows that existed
/// then (<c>AdminCatalogService.EligibilityChange</c>). A row that appears later therefore ends where the rows that
/// existed at the time ended: excluded or taken down, or back to normal after a later include of a narrower or broader
/// scope. Takedown wins over exclusion; include never lifts a takedown.
/// <para>Restores are not replayed, exactly as the admin side (<c>ModerationRestore.Imposed</c>): a restore lifts only
/// the takedowns of its own target, which it marks reversed (so they are no longer standing). Replaying it would let a
/// restore of one scope (a source) lift the standing takedown of another (the application) for newly seen rows.</para>
/// </summary>
public static class ModerationReplay
{
    public const string Exclude = "exclude";
    public const string Include = "include";
    public const string Takedown = "takedown";
    public const string Restore = "restore";

    /// <summary>The actions that matter: exclusions and takedowns that were not reversed, and every include (never
    /// marked reversed itself). Restores are not among them: their effect is the reversal of their target's takedowns.</summary>
    public static readonly IReadOnlyList<string> Actions = [Exclude, Include, Takedown];

    /// <summary>The actions that can lift an earlier decision when replayed (never marked reversed themselves).</summary>
    public static readonly IReadOnlyList<string> Lifting = [Include];

    /// <summary>The moderation state the standing actions leave: <see cref="Eligibility.Excluded"/>,
    /// <see cref="Eligibility.TakenDown"/>, or null when they leave the row to the normal rules. Restores in
    /// <paramref name="actions"/> are ignored (see the type summary).</summary>
    public static Eligibility? Replay(IEnumerable<(DateTime At, long Id, string Action)> actions)
    {
        Eligibility? state = null;
        foreach (var (_, _, action) in actions.OrderBy(a => a.At).ThenBy(a => a.Id))
        {
            state = action switch
            {
                Exclude when state != Eligibility.TakenDown => Eligibility.Excluded,
                Include when state == Eligibility.Excluded => null,
                Takedown => Eligibility.TakenDown,
                _ => state,
            };
        }

        return state;
    }

    /// <summary>The eligibility an existing row gets when <paramref name="imposed"/> applies to it: TakenDown always
    /// wins; Excluded replaces anything but TakenDown.</summary>
    public static Eligibility Merge(Eligibility current, Eligibility imposed) => imposed switch
    {
        Eligibility.TakenDown => Eligibility.TakenDown,
        Eligibility.Excluded when current != Eligibility.TakenDown => Eligibility.Excluded,
        _ => current,
    };
}

/// <summary>
/// The moderation actions that can cover rows of one observation batch, loaded once per batch (not per row) and indexed by scope.
/// Scopes match the admin module exactly: <c>source</c> (Sources.Id), <c>application</c>, <c>variant</c>, <c>version</c>,
/// and <c>observation</c> (a DownloadLinks.Id, which stands for the version-source pair of that link; only this source's
/// links matter here). An application action covers the variants of the application and of every application merged
/// into it, the merge group the variants are published under (<see cref="ApplicationMerges"/>): a row of a merged
/// application is covered by the actions of every application along its merge chain (<see cref="MergeChain"/>), the
/// same coverage as <c>ModerationRestore</c> on the admin side. Only standing actions are loaded and replayed
/// (<see cref="ModerationReplay"/>: unreversed exclusions/takedowns and includes; restores are not replayed).
/// </summary>
internal sealed class ModerationScope
{
    private const int Chunk = 1000;
    private readonly List<Entry> _source = [];
    private readonly Dictionary<long, List<Entry>> _application = [];
    private readonly Dictionary<long, List<Entry>> _variant = [];
    private readonly Dictionary<long, List<Entry>> _version = [];
    private readonly Dictionary<long, List<Entry>> _observation = [];
    private readonly IReadOnlyDictionary<long, long> _merges;

    private ModerationScope(IReadOnlyDictionary<long, long> merges) => _merges = merges;

    private sealed class Entry
    {
        public long Id { get; set; }
        public DateTime At { get; set; }
        public string Action { get; set; } = "";
        public string TargetType { get; set; } = "";
        /// <summary>TargetId, except for an observation: the VersionId of its link.</summary>
        public long ScopeKey { get; set; }
    }

    public bool IsEmpty => _source.Count + _application.Count + _variant.Count + _version.Count + _observation.Count == 0;

    // Exclusions/takedowns count until reversed; includes are never marked reversed. Restores are not loaded: a restore
    // acts only by reversing its own target's takedowns (ModerationRestore.Imposed, the admin side's rule).
    private const string Active = "ma.Action IN @actions AND (ma.ReversedAt IS NULL OR ma.Action IN @lifting)";

    /// <summary>The applications whose application-scope actions cover a variant of <paramref name="applicationId"/>:
    /// itself and every application along its merge chain, the intermediate hops included, up to
    /// <see cref="ApplicationMerges.MaxDepth"/> hops (the hops <see cref="ApplicationMerges.Resolve"/> follows), stopping
    /// at a cycle. The same chain as <c>ModerationRestore.MergeChain</c>.</summary>
    public static IReadOnlyList<long> MergeChain(long applicationId, IReadOnlyDictionary<long, long> mergedInto)
    {
        var chain = new List<long> { applicationId };
        var current = applicationId;
        for (var hop = 0; hop < ApplicationMerges.MaxDepth && mergedInto.TryGetValue(current, out var next) && !chain.Contains(next); hop++)
        {
            chain.Add(next);
            current = next;
        }

        return chain;
    }

    /// <param name="merges">The merge graph of the batch transaction (<see cref="ApplicationMerges.LoadAsync"/>).</param>
    public static async Task<ModerationScope> LoadAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, IReadOnlyList<string> bundles,
        IReadOnlyDictionary<long, long> merges, CancellationToken ct)
    {
        var scope = new ModerationScope(merges);
        var actions = ModerationReplay.Actions.ToArray();
        var lifting = ModerationReplay.Lifting.ToArray();

        scope.Add(await c.QueryAsync<Entry>(new CommandDefinition($"""
            SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId AS ScopeKey FROM ModerationActions ma
            WHERE ma.TargetType = 'source' AND ma.TargetId = @sourceId AND {Active}
            """, new { sourceId, actions, lifting }, tx, cancellationToken: ct)));

        // Every application the observation's listings can land in has one of these bundle ids.
        var appIds = new List<long>();
        foreach (var chunk in bundles.Chunk(Chunk))
            appIds.AddRange(await c.QueryAsync<long>(new CommandDefinition(
                "SELECT Id FROM Applications WHERE CanonicalBundleId IN @chunk", new { chunk }, tx, cancellationToken: ct)));

        // Application-scope actions also of the applications those are merged into, along the whole chain (another
        // bundle id each).
        var chained = appIds.SelectMany(a => MergeChain(a, merges)).Distinct().ToList();
        foreach (var apps in chained.Chunk(Chunk))
            scope.Add(await c.QueryAsync<Entry>(new CommandDefinition($"""
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId AS ScopeKey FROM ModerationActions ma
                WHERE ma.TargetType = 'application' AND ma.TargetId IN @apps AND {Active}
                """, new { apps, actions, lifting }, tx, cancellationToken: ct)));

        foreach (var apps in appIds.Distinct().Chunk(Chunk))
        {
            scope.Add(await c.QueryAsync<Entry>(new CommandDefinition($"""
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId AS ScopeKey FROM ModerationActions ma
                JOIN Variants v ON v.Id = ma.TargetId
                WHERE ma.TargetType = 'variant' AND v.ApplicationId IN @apps AND {Active}
                UNION ALL
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, ma.TargetId FROM ModerationActions ma
                JOIN Versions ver ON ver.Id = ma.TargetId JOIN Variants v ON v.Id = ver.VariantId
                WHERE ma.TargetType = 'version' AND v.ApplicationId IN @apps AND {Active}
                UNION ALL
                SELECT ma.Id, ma.At, ma.Action, ma.TargetType, l.VersionId FROM ModerationActions ma
                JOIN DownloadLinks l ON l.Id = ma.TargetId JOIN Versions ver ON ver.Id = l.VersionId JOIN Variants v ON v.Id = ver.VariantId
                WHERE ma.TargetType = 'observation' AND l.SourceId = @sourceId AND v.ApplicationId IN @apps AND {Active}
                """, new { apps, sourceId, actions, lifting }, tx, cancellationToken: ct)));
        }

        return scope;
    }

    private void Add(IEnumerable<Entry> entries)
    {
        foreach (var e in entries)
        {
            var map = e.TargetType switch
            {
                "source" => null,
                "application" => _application,
                "variant" => _variant,
                "version" => _version,
                "observation" => _observation,
                _ => throw new InvalidOperationException($"Unexpected moderation target type '{e.TargetType}'."),
            };
            if (map is null) _source.Add(e);
            else (map.TryGetValue(e.ScopeKey, out var list) ? list : map[e.ScopeKey] = []).Add(e);
        }
    }

    /// <summary>The moderation state imposed on this source's row for the version, or null. <paramref name="applicationId"/>
    /// is the variant's own application; the actions of the applications it is merged into apply too.</summary>
    public Eligibility? Imposed(long applicationId, long variantId, long versionId)
    {
        if (IsEmpty) return null;
        IEnumerable<Entry> covering = _source;
        foreach (var app in MergeChain(applicationId, _merges))
            if (_application.TryGetValue(app, out var a)) covering = covering.Concat(a);
        if (_variant.TryGetValue(variantId, out var v)) covering = covering.Concat(v);
        if (_version.TryGetValue(versionId, out var ver)) covering = covering.Concat(ver);
        if (_observation.TryGetValue(versionId, out var o)) covering = covering.Concat(o);
        // The same action can arrive twice (an observation on two links of one version is two actions, never one twice).
        return ModerationReplay.Replay(covering.DistinctBy(e => e.Id).Select(e => (e.At, e.Id, e.Action)));
    }
}
