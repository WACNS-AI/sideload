using Dapper;
using IPAHub.Application.Sources;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>
/// Reads <c>Sources.SettingsJson</c> for the ingestion adapter context (spec §7), e.g. the bundle id and name a
/// GitHub-releases source is configured with. Returns null for an unknown source or one without settings.
/// </summary>
public sealed class SourceSettingsReader(Db db) : ISourceSettingsReader
{
    public async Task<string?> GetSettingsJsonAsync(long sourceId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT SettingsJson FROM Sources WHERE Id = @id", new { id = sourceId }, cancellationToken: ct));
    }
}
