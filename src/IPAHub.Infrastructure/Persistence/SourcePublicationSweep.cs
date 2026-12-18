using Dapper;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Re-evaluates what one source supplied after its publishability changed without an observation (spec §8, §10): an
/// admin quarantined or blocked it, revoked or granted its rights, or changed its status. Ingestion skips the writer when
/// the upstream answers 304 or the same content hash, so without this a blocked source's filled display fields and tags
/// would stay published until some source's document for the application changed.
/// <list type="bullet">
/// <item>Display fields (subtitle, description, icon, developer, category) the source filled for an application whose
/// provider is publishable are dropped while it is not publishable (<see cref="DisplayPrecedence.Withhold"/>, the rule the
/// writer applies on every observation). The applications the source is the provider of are re-checked too: once it
/// becomes publishable, their display is published again, without what unpublishable sources filled meanwhile.</item>
/// <item>The published tags of every application the source stated tags for or lists are brought in line with the
/// sources that count for it now (<see cref="ApplicationTagSync.ReconcileAsync"/>), both ways: a source that became
/// publishable again gets its tags back.</item>
/// </list>
/// Runs after the admin change committed, never inside its transaction (that one holds the <c>Sources</c> row the writer
/// reads <c>FOR SHARE</c> after taking bundle locks: the opposite order). Applications are handled in batches of short
/// transactions that first lock their bundle ids in index order, as the writer does, so a sweep and an observation of the
/// same application never interleave; a batch that hits a deadlock or lock wait timeout is retried. Every batch that
/// changed something bumps the catalog revision. Idempotent: a second run changes nothing.
/// </summary>
public static class SourcePublicationSweep
{
    /// <summary>Applications per batch transaction.</summary>
    public const int BatchSize = 200;

    /// <summary>Sweeps the applications <paramref name="sourceId"/> supplied a field or tags for, or lists. Returns the
    /// number of applications whose published display fields or tags changed.</summary>
    public static async Task<int> ApplyAsync(Db db, long sourceId, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        // Plain read: each batch re-reads its applications under their bundle locks.
        var apps = (await c.QueryAsync<(long Id, string Bundle)>(new CommandDefinition("""
            SELECT a.Id, a.CanonicalBundleId FROM Applications a
            WHERE a.DisplaySourceId = @sourceId
               OR a.SubtitleSourceId = @sourceId OR a.DescriptionSourceId = @sourceId OR a.IconSourceId = @sourceId
               OR a.DeveloperSourceId = @sourceId OR a.CategorySourceId = @sourceId
            UNION
            SELECT a.Id, a.CanonicalBundleId FROM ApplicationTagSources ats JOIN Applications a ON a.Id = ats.ApplicationId
            WHERE ats.SourceId = @sourceId
            UNION
            SELECT a.Id, a.CanonicalBundleId FROM VersionSources vs
            JOIN Versions ver ON ver.Id = vs.VersionId
            JOIN Variants v ON v.Id = ver.VariantId
            JOIN Applications a ON a.Id = v.ApplicationId
            WHERE vs.SourceId = @sourceId AND vs.AbsentSince IS NULL
              AND EXISTS (SELECT 1 FROM ApplicationTagSources x WHERE x.ApplicationId = a.Id)
            """, new { sourceId }, cancellationToken: ct))).ToList();

        var changed = 0;
        foreach (var batch in Batches(apps, BatchSize))
        {
            ct.ThrowIfCancellationRequested();
            var bundles = batch.Select(a => a.Bundle).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            await CatalogWriter.EnsureBundleLockRowsAsync(c, bundles, ct);
            changed += await CatalogWriter.InTransactionAsync(c, tx => SweepBatchAsync(c, tx, batch, bundles, now.UtcDateTime, ct), ct);
        }

        return changed;
    }

    /// <summary>The applications cut into batches of about <paramref name="size"/>, sorted by bundle id (as the writer
    /// sorts) then id, never splitting one bundle id (case variants included) across batches.</summary>
    public static IReadOnlyList<IReadOnlyList<(long Id, string Bundle)>> Batches(IReadOnlyList<(long Id, string Bundle)> apps, int size)
    {
        size = Math.Max(1, size);
        var batches = new List<IReadOnlyList<(long Id, string Bundle)>>();
        var current = new List<(long Id, string Bundle)>();
        var groups = apps
            .DistinctBy(a => a.Id)
            .OrderBy(a => a.Bundle, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.Bundle, StringComparer.Ordinal)
            .ThenBy(a => a.Id)
            .GroupBy(a => a.Bundle, StringComparer.OrdinalIgnoreCase);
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

    private static async Task<int> SweepBatchAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyList<(long Id, string Bundle)> batch,
        IReadOnlyList<string> bundles, DateTime now, CancellationToken ct)
    {
        // The writer's lock order: bundle ids first, in index order, in one statement.
        await c.QueryAsync<string>(new CommandDefinition(
            "SELECT CanonicalBundleId FROM ApplicationBundleLocks WHERE CanonicalBundleId IN @bundles ORDER BY CanonicalBundleId FOR UPDATE",
            new { bundles }, tx, cancellationToken: ct));

        var changed = 0;
        foreach (var appId in batch.Select(a => a.Id).Order())
        {
            var found = await c.QuerySingleOrDefaultAsync<CatalogWriter.FoundApp>(new CommandDefinition(
                CatalogWriter.AppDisplaySql, new { appId }, tx, cancellationToken: ct));
            if (found is null) continue; // deleted meanwhile

            var current = found.Current;
            var suppliers = await CatalogWriter.SourcesPublishableAsync(c, tx, DisplayPrecedence.FieldSuppliers(current), ct);
            var providerPublishable = found.ProviderPublishable;
            var kept = DisplayPrecedence.Withhold(current, providerPublishable,
                id => id == current.DisplaySourceId ? providerPublishable : suppliers.GetValueOrDefault(id));
            var appChanged = false;
            if (kept != current)
            {
                await c.ExecuteAsync(new CommandDefinition("""
                    UPDATE Applications SET Subtitle = @Subtitle, Description = @Description, IconUrl = @IconUrl, DeveloperId = @DeveloperId,
                      Category = @Category, SubtitleSourceId = @SubtitleSourceId, DescriptionSourceId = @DescriptionSourceId,
                      IconSourceId = @IconSourceId, DeveloperSourceId = @DeveloperSourceId, CategorySourceId = @CategorySourceId
                    WHERE Id = @appId
                    """, new
                {
                    kept.Subtitle,
                    kept.Description,
                    kept.IconUrl,
                    kept.DeveloperId,
                    Category = kept.Category.ToString(),
                    kept.SubtitleSourceId,
                    kept.DescriptionSourceId,
                    kept.IconSourceId,
                    kept.DeveloperSourceId,
                    kept.CategorySourceId,
                    appId,
                }, tx, cancellationToken: ct));
                appChanged = true;
            }

            if (await ApplicationTagSync.ReconcileAsync(c, tx, appId, ct) > 0) appChanged = true;
            if (appChanged) changed++;
        }

        // Last statement before the commit, so the hot CatalogState row is locked only for an instant.
        if (changed > 0) await CatalogWriter.BumpRevisionAsync(c, tx, now, ct);
        return changed;
    }
}
