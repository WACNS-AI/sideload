using Dapper;
using IPAHub.Domain;
using MySqlConnector;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Finds the source an address or a document already belongs to. An exact address (or alias) is one lookup on the unique
/// index; otherwise the addresses of all sources are compared by <see cref="SourceUrlIdentity"/>, which SQL cannot
/// compute. That reads one short row per source (hundreds, spec §17: 500), on rare writes only. The unique index still
/// decides exact races; two administrators adding two spellings at the same instant are not serialized.
/// </summary>
internal static class SourceDuplicates
{
    /// <summary>The source registered under <paramref name="canonicalUrl"/> or an equivalent address, or null.</summary>
    /// <param name="sourceFilter">A fixed SQL condition on source alias <c>s</c>, e.g. the published rule; never input.</param>
    public static async Task<long?> FindByUrlAsync(MySqlConnection c, MySqlTransaction? tx, string canonicalUrl, CancellationToken ct,
        string sourceFilter = "TRUE")
    {
        var exact = await c.ExecuteScalarAsync<long?>(new CommandDefinition($"""
            SELECT s.Id FROM Sources s WHERE s.UrlHash = @hash AND {sourceFilter}
            UNION ALL SELECT s.Id FROM SourceAliases a JOIN Sources s ON s.Id = a.SourceId WHERE a.UrlHash = @hash AND {sourceFilter}
            LIMIT 1
            """, new { hash = UrlCanonicalizer.Hash(canonicalUrl) }, tx, cancellationToken: ct));
        if (exact is not null) return exact;
        return (await KeysAsync(c, tx, ct, sourceFilter)).TryGetValue(SourceUrlIdentity.Key(canonicalUrl), out var id) ? id : null;
    }

    /// <summary>Every source's address identities (its own address and its aliases), mapped to the lowest source id.</summary>
    public static async Task<IReadOnlyDictionary<string, long>> KeysAsync(MySqlConnection c, MySqlTransaction? tx, CancellationToken ct,
        string sourceFilter = "TRUE")
    {
        var keys = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (id, url) in (await c.QueryAsync<(long Id, string Url)>(new CommandDefinition($"""
                     SELECT s.Id, s.CanonicalUrl FROM Sources s WHERE {sourceFilter}
                     UNION ALL SELECT s.Id, a.Url FROM SourceAliases a JOIN Sources s ON s.Id = a.SourceId WHERE {sourceFilter}
                     """, transaction: tx, cancellationToken: ct))).OrderBy(r => r.Id))
            keys.TryAdd(SourceUrlIdentity.Key(url), id);
        return keys;
    }

    /// <summary>The first other source whose current document has this SHA-256, or null.</summary>
    public static async Task<long?> FindByContentAsync(MySqlConnection c, string contentHash, long? exceptSourceId, CancellationToken ct) =>
        await c.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT Id FROM Sources WHERE LastContentHash = @contentHash AND Id <> @except ORDER BY Id LIMIT 1",
            new { contentHash, except = exceptSourceId ?? 0 }, cancellationToken: ct));
}
