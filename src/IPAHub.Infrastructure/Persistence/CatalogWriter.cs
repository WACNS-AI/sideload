using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Transactional upsert of one source observation (spec §6, §8). Idempotent: applying the same observation twice
/// changes nothing but LastSeenAt. Listings the source stopped listing get AbsentSince (not deleted); the reader keeps
/// publishing them for the grace period. Existing moderation decisions (Excluded, TakenDown) are never overwritten.
/// </summary>
public sealed class CatalogWriter(Db db) : ICatalogWriter
{
    public Task<ObservationResult> ApplyObservationAsync(SourceRecord source, IReadOnlyList<NormalizedListing> listings,
        DateTimeOffset observedAt, CancellationToken ct) =>
        db.InTransactionAsync((c, tx) => Apply(c, tx, source, listings, observedAt.UtcDateTime, ct), ct);

    private static async Task<ObservationResult> Apply(MySqlConnection c, MySqlTransaction tx, SourceRecord source,
        IReadOnlyList<NormalizedListing> listings, DateTime now, CancellationToken ct)
    {
        int newApps = 0, newVariants = 0, newVersions = 0, newLinks = 0;
        var permitted = source.RightsState == RightsState.Permitted;
        var authoritative = source.TrustState == TrustState.PublisherVerified;

        foreach (var l in listings)
        {
            ct.ThrowIfCancellationRequested();
            long? developerId = null;
            if (l.Developer is not null && l.DeveloperKey is { Length: > 0 })
            {
                developerId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Developers (Name, NameKey, CreatedAt) VALUES (@Name, @Key, @now)
                    ON DUPLICATE KEY UPDATE Id = LAST_INSERT_ID(Id);
                    SELECT LAST_INSERT_ID();
                    """, new { Name = l.Developer, Key = l.DeveloperKey, now }, tx, cancellationToken: ct));
            }

            // Application: by bundle ID. When admins split one bundle ID into several applications, the one that
            // already owns this variant key wins; otherwise the oldest.
            var appId = await c.ExecuteScalarAsync<long?>(new CommandDefinition("""
                SELECT a.Id FROM Applications a
                LEFT JOIN Variants v ON v.ApplicationId = a.Id AND v.VariantKey = @VariantKey
                WHERE a.CanonicalBundleId = @Bundle AND a.MergedIntoId IS NULL
                ORDER BY (v.Id IS NOT NULL) DESC, a.Id
                LIMIT 1
                """, new { Bundle = l.CanonicalBundleId, l.VariantKey }, tx, cancellationToken: ct));

            if (appId is null)
            {
                appId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Applications (CanonicalBundleId, DeveloperId, Name, Subtitle, Description, IconUrl, Category, CreatedAt, UpdatedAt)
                    VALUES (@Bundle, @DeveloperId, @Name, @Subtitle, @Description, @IconUrl, @Category, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    Bundle = l.CanonicalBundleId,
                    DeveloperId = developerId,
                    l.Name,
                    l.Subtitle,
                    l.Description,
                    l.IconUrl,
                    Category = l.Category.ToString(),
                    now,
                }, tx, cancellationToken: ct));
                newApps++;
            }
            else
            {
                // Display precedence (spec §8): a publisher-verified source overwrites; others only fill gaps.
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET
                      DeveloperId = CASE WHEN @auth OR DeveloperId IS NULL THEN COALESCE(@DeveloperId, DeveloperId) ELSE DeveloperId END,
                      Name = CASE WHEN @auth THEN @Name ELSE Name END,
                      Subtitle = CASE WHEN @auth OR Subtitle IS NULL THEN COALESCE(@Subtitle, Subtitle) ELSE Subtitle END,
                      Description = CASE WHEN @auth OR Description IS NULL THEN COALESCE(@Description, Description) ELSE Description END,
                      IconUrl = CASE WHEN @auth OR IconUrl IS NULL THEN COALESCE(@IconUrl, IconUrl) ELSE IconUrl END,
                      Category = CASE WHEN CategoryLocked = 0 AND (Category = 'Unknown' OR @auth) AND @Category <> 'Unknown' THEN @Category ELSE Category END
                    WHERE Id = @appId
                    """, new
                {
                    auth = authoritative,
                    DeveloperId = developerId,
                    l.Name,
                    l.Subtitle,
                    l.Description,
                    l.IconUrl,
                    Category = l.Category.ToString(),
                    appId,
                }, tx, cancellationToken: ct));
            }

            var variantId = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT Id FROM Variants WHERE ApplicationId = @appId AND VariantKey = @VariantKey",
                new { appId, l.VariantKey }, tx, cancellationToken: ct));
            if (variantId is null)
            {
                variantId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                    INSERT INTO Variants (ApplicationId, VariantKey, Label, ModificationType, ProvenanceState, CreatedAt, UpdatedAt)
                    VALUES (@appId, @VariantKey, @Label, @Mod, @Prov, @now, @now);
                    SELECT LAST_INSERT_ID();
                    """, new
                {
                    appId,
                    l.VariantKey,
                    Label = l.VariantLabel,
                    Mod = l.Modification.ToString(),
                    Prov = (authoritative ? ProvenanceState.PublisherClaimed : ProvenanceState.Unverified).ToString(),
                    now,
                }, tx, cancellationToken: ct));
                newVariants++;
            }
            else if (l.Modification != ModificationType.Unknown)
            {
                await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE Variants SET ModificationType = @Mod, UpdatedAt = @now WHERE Id = @variantId AND ModificationType = 'Unknown'",
                    new { Mod = l.Modification.ToString(), now, variantId }, tx, cancellationToken: ct));
            }

            DateTime? latestRelease = null;
            var anyNew = false;
            foreach (var v in l.Versions)
            {
                var versionId = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT Id FROM Versions WHERE VariantId = @variantId AND VersionRaw = @VersionRaw AND BuildRaw = @BuildRaw",
                    new { variantId, v.VersionRaw, v.BuildRaw }, tx, cancellationToken: ct));
                if (versionId is null)
                {
                    versionId = await c.ExecuteScalarAsync<long>(new CommandDefinition("""
                        INSERT INTO Versions (VariantId, VersionRaw, BuildRaw, ReleaseDate, MinOS, Changelog, MetadataHash, FirstSeenAt, LastSeenAt)
                        VALUES (@variantId, @VersionRaw, @BuildRaw, @ReleaseDate, @MinOS, @Changelog, @MetadataHash, @now, @now);
                        SELECT LAST_INSERT_ID();
                        """, new
                    {
                        variantId,
                        v.VersionRaw,
                        v.BuildRaw,
                        ReleaseDate = v.ReleaseDate?.UtcDateTime,
                        v.MinOS,
                        v.Changelog,
                        v.MetadataHash,
                        now,
                    }, tx, cancellationToken: ct));
                    newVersions++;
                    anyNew = true;
                }
                else
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE Versions SET LastSeenAt = @now,
                          ReleaseDate = COALESCE(ReleaseDate, @ReleaseDate), MinOS = COALESCE(MinOS, @MinOS),
                          Changelog = COALESCE(Changelog, @Changelog)
                        WHERE Id = @versionId
                        """, new { now, ReleaseDate = v.ReleaseDate?.UtcDateTime, v.MinOS, v.Changelog, versionId }, tx, cancellationToken: ct));
                }

                if (v.ReleaseDate is { } rd && (latestRelease is null || rd.UtcDateTime > latestRelease)) latestRelease = rd.UtcDateTime;

                await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO VersionSources (VersionId, SourceId, ExternalEntryId, FirstSeenAt, LastSeenAt, AbsentSince, Eligibility, RawMetadata)
                    VALUES (@versionId, @SourceId, @Ext, @now, @now, NULL, @Elig, @Raw)
                    ON DUPLICATE KEY UPDATE LastSeenAt = @now, AbsentSince = NULL, RawMetadata = @Raw,
                      Eligibility = CASE
                        WHEN Eligibility IN ('PendingReview','Absent') AND @permitted THEN 'Eligible'
                        WHEN Eligibility = 'Absent' THEN 'PendingReview'
                        ELSE Eligibility END
                    """, new
                {
                    versionId,
                    SourceId = source.Id,
                    Ext = l.ExternalEntryId ?? string.Empty,
                    now,
                    Elig = (permitted ? Eligibility.Eligible : Eligibility.PendingReview).ToString(),
                    Raw = l.RawJson,
                    permitted,
                }, tx, cancellationToken: ct));

                var linkExisted = await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT Id FROM DownloadLinks WHERE VersionId = @versionId AND SourceId = @SourceId AND UrlHash = @UrlHash",
                    new { versionId, SourceId = source.Id, UrlHash = v.DownloadUrlHash }, tx, cancellationToken: ct));
                if (linkExisted is null)
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        INSERT INTO DownloadLinks (VersionId, SourceId, Url, UrlHash, SizeBytes, Sha256Claimed, State, RightsState, NextCheckAt, FirstSeenAt, LastSeenAt)
                        VALUES (@versionId, @SourceId, @Url, @UrlHash, @SizeBytes, @Sha, 'Unknown', 'Unknown', @now, @now, @now)
                        """, new
                    {
                        versionId,
                        SourceId = source.Id,
                        Url = v.DownloadUrl,
                        UrlHash = v.DownloadUrlHash,
                        v.SizeBytes,
                        Sha = v.Sha256Claimed,
                        now,
                    }, tx, cancellationToken: ct));
                    newLinks++;
                    anyNew = true;
                }
                else
                {
                    await c.ExecuteAsync(new CommandDefinition("""
                        UPDATE DownloadLinks SET LastSeenAt = @now, SizeBytes = COALESCE(@SizeBytes, SizeBytes),
                          Sha256Claimed = COALESCE(@Sha, Sha256Claimed)
                        WHERE Id = @linkExisted
                        """, new { now, v.SizeBytes, Sha = v.Sha256Claimed, linkExisted }, tx, cancellationToken: ct));
                }
            }

            if (anyNew || latestRelease is not null)
            {
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET
                      LatestReleaseDate = CASE WHEN @latest IS NOT NULL AND (LatestReleaseDate IS NULL OR @latest > LatestReleaseDate) THEN @latest ELSE LatestReleaseDate END,
                      UpdatedAt = CASE WHEN @anyNew THEN @now ELSE UpdatedAt END
                    WHERE Id = @appId
                    """, new { latest = latestRelease, anyNew, now, appId }, tx, cancellationToken: ct));
            }

            if (l.Screenshots.Count > 0)
            {
                var has = await c.ExecuteScalarAsync<int>(new CommandDefinition(
                    "SELECT COUNT(*) FROM Screenshots WHERE ApplicationId = @appId", new { appId }, tx, cancellationToken: ct));
                if (has == 0)
                {
                    var order = 0;
                    foreach (var shot in l.Screenshots)
                        await c.ExecuteAsync(new CommandDefinition(
                            "INSERT INTO Screenshots (ApplicationId, Url, SortOrder, SourceId) VALUES (@appId, @shot, @order, @sid)",
                            new { appId, shot, order = order++, sid = source.Id }, tx, cancellationToken: ct));
                }
            }

            foreach (var tag in l.Tags)
            {
                var slug = TextNormalizer.NameKey(tag);
                if (slug.Length == 0) continue;
                if (slug.Length > 64) slug = slug[..64];
                var tagId = await c.ExecuteScalarAsync<int>(new CommandDefinition("""
                    INSERT INTO Tags (Slug, Name) VALUES (@slug, @tag) ON DUPLICATE KEY UPDATE Id = LAST_INSERT_ID(Id);
                    SELECT LAST_INSERT_ID();
                    """, new { slug, tag }, tx, cancellationToken: ct));
                await c.ExecuteAsync(new CommandDefinition(
                    "INSERT IGNORE INTO ApplicationTags (ApplicationId, TagId) VALUES (@appId, @tagId)",
                    new { appId, tagId }, tx, cancellationToken: ct));
            }
        }

        // Listings this source no longer lists: absent observation, not deletion (spec §8).
        var markedAbsent = await c.ExecuteAsync(new CommandDefinition("""
            UPDATE VersionSources SET AbsentSince = @now
            WHERE SourceId = @sid AND LastSeenAt < @now AND AbsentSince IS NULL
            """, new { sid = source.Id, now }, tx, cancellationToken: ct));

        var changed = newApps + newVariants + newVersions + newLinks + markedAbsent > 0;
        if (changed)
        {
            await c.ExecuteAsync(new CommandDefinition("""
                UPDATE CatalogState SET Revision = Revision + 1, DirtySince = COALESCE(DirtySince, @now), UpdatedAt = @now WHERE Id = 1
                """, new { now }, tx, cancellationToken: ct));
        }

        return new ObservationResult(listings.Count, newApps, newVariants, newVersions, newLinks, markedAbsent, changed);
    }
}
