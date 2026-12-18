using System.Globalization;
using Dapper;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Storage;

/// <summary>Which generation the rollback pin holds, so <see cref="FilePublicationStore.Prune"/> never deletes it.</summary>
public interface IPinnedGenerationSource
{
    /// <summary>The generation of the pinned publication, or null when publication is not pinned. Throws when the pin
    /// cannot be read; the caller then deletes nothing.</summary>
    string? PinnedGeneration();
}

/// <summary>
/// Reads the pin <see cref="MySqlPublicationControl"/> writes: the SystemSettings row <see cref="MySqlPublicationControl.PinKey"/>
/// holds a publication id, and Publications names its generation. Synchronous because pruning is.
/// </summary>
public sealed class MySqlPinnedGenerationSource(Db db) : IPinnedGenerationSource
{
    private const int TimeoutSeconds = 15;

    /// <summary>A pin source over <paramref name="options"/>, or null when no connection string is configured (then
    /// there is no database, hence no pin).</summary>
    public static MySqlPinnedGenerationSource? TryCreate(DatabaseOptions? options) =>
        options is null || string.IsNullOrWhiteSpace(options.ConnectionString) ? null : new MySqlPinnedGenerationSource(new Db(Microsoft.Extensions.Options.Options.Create(options)));

    public string? PinnedGeneration()
    {
        using var c = new MySqlConnection(db.ConnectionString);
        c.Open();
        var value = c.QuerySingleOrDefault<string>(new CommandDefinition(
            "SELECT Value FROM SystemSettings WHERE `Key` = @key", new { key = MySqlPublicationControl.PinKey }, commandTimeout: TimeoutSeconds));
        if (value is null || !long.TryParse(value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0) return null;
        return c.QuerySingleOrDefault<string>(new CommandDefinition(
            "SELECT Generation FROM Publications WHERE Id = @id", new { id }, commandTimeout: TimeoutSeconds));
    }
}
