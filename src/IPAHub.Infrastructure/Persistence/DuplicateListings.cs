using Dapper;
using IPAHub.Infrastructure.ReadModels;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>One file a published listing (variant) links to. <see cref="App"/> is the application it is listed under,
/// <see cref="Bundle"/> the bundle id the build carries, <see cref="Publisher"/> whether a publisher-verified source
/// links it.</summary>
internal readonly record struct ListingFile(long App, string Bundle, long VariantId, string UrlHash, bool Publisher);

/// <summary>
/// Listings that only repeat another one: the same files of the same bundle id under a second name (two sources calling
/// one app "OpenJKDF2" and "Jedi Knight"). Variants are keyed by name, so ingestion keeps both; public reads and exports
/// show one. Decided from the published links on every read and never stored, so the listing comes back by itself as soon
/// as it offers a file of its own.
/// <para>A listing repeats another only when every file it links to is also a file of the other. Different mods that share
/// a bundle id link to different files and always stay separate (spec §8). A shared address is the same download now,
/// whatever version each source calls it; it is no claim about older content of that address.</para>
/// </summary>
internal static class DuplicateListings
{
    /// <summary>Maps each repeated variant to the variant that stays. A listing of a publisher-verified source stays over
    /// one that has none, so no other source can absorb an official listing; then the one with more files, then the
    /// older one.</summary>
    public static IReadOnlyDictionary<long, long> Find(IEnumerable<ListingFile> files)
    {
        var result = new Dictionary<long, long>();
        foreach (var app in files.GroupBy(f => (f.App, Bundle: f.Bundle.ToLowerInvariant())))
        {
            var kept = new List<(long Id, HashSet<string> Files)>();
            var listings = app.GroupBy(f => f.VariantId)
                .Select(g => (Id: g.Key, Files: g.Select(f => f.UrlHash).ToHashSet(StringComparer.Ordinal), Publisher: g.Any(f => f.Publisher)))
                .OrderByDescending(l => l.Publisher).ThenByDescending(l => l.Files.Count).ThenBy(l => l.Id);
            foreach (var l in listings)
            {
                var original = kept.FirstOrDefault(k => l.Files.IsSubsetOf(k.Files));
                if (original.Files is null) kept.Add((l.Id, l.Files));
                else result[l.Id] = original.Id;
            }
        }

        return result;
    }

    /// <summary>The repeated listings among the published variants of <paramref name="owners"/> (application → the
    /// application it is listed under). Callers pass only applications that can have more than one listing.</summary>
    public static async Task<IReadOnlyDictionary<long, long>> LoadAsync(MySqlConnection c, MySqlTransaction tx, IReadOnlyDictionary<long, long> owners,
        DateTime grace, CancellationToken ct)
    {
        var files = new List<ListingFile>();
        foreach (var chunk in owners.Keys.Order().Chunk(5000))
        {
            var rows = await c.QueryAsync<(long Owner, string Bundle, long VariantId, string UrlHash, long Publisher)>(new CommandDefinition($"""
                SELECT /*+ JOIN_FIXED_ORDER() */ v.ApplicationId, oa.CanonicalBundleId, v.Id, l.UrlHash, MAX(s.TrustState = 'PublisherVerified')
                FROM Variants v
                JOIN Applications oa ON oa.Id = v.ApplicationId
                JOIN Versions ver ON ver.VariantId = v.Id
                {PublishedFilter.ListingJoins("ver", "")}
                WHERE v.ApplicationId IN @chunk AND {PublishedFilter.Listing("")}
                GROUP BY v.ApplicationId, oa.CanonicalBundleId, v.Id, l.UrlHash
                """, new { chunk, grace }, tx, commandTimeout: 600, cancellationToken: ct));
            files.AddRange(rows.Select(r => new ListingFile(owners[r.Owner], r.Bundle, r.VariantId, r.UrlHash, r.Publisher == 1)));
        }

        return Find(files);
    }
}
