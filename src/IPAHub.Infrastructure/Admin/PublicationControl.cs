using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// <see cref="IPublicationControl"/> over MySQL:
/// <list type="bullet">
/// <item>the lock is <c>GET_LOCK</c> on a name derived from the database name, so every instance of one deployment
/// shares it while other databases on the same server (other deployments, test databases) do not;</item>
/// <item>the pin is the SystemSettings row <see cref="PinKey"/> whose value is the pinned publication id (UpdatedAt and
/// UpdatedBy say when and by whom), visible in the admin settings list;</item>
/// <item>revocation is read from ModerationActions (unreversed takedowns and exclusions recorded after the generation
/// was built) and from the sources the generation was built with (its sources.json) that are no longer publishable
/// under <see cref="PublicationPolicy.SourceIsPublishable"/>.</item>
/// </list>
/// </summary>
public sealed class MySqlPublicationControl(Db db, IPublicationStore store) : IPublicationControl
{
    public const string PinKey = "Publication:PinnedGeneration";

    /// <summary>Moderation actions that take listings out of publication.</summary>
    public static readonly IReadOnlyList<string> RevokingActions = [ModerationActions.Takedown, ModerationActions.Exclude];

    private const int IdsPerQuery = 500;

    /// <summary>The lock name for one database: GET_LOCK names are server-wide and at most 64 characters.</summary>
    public static string LockName(string database) =>
        "ipahub_publication_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(database)))[..24];

    public async Task<IAsyncDisposable?> TryLockAsync(TimeSpan wait, CancellationToken ct)
    {
        var c = await db.OpenAsync(ct);
        try
        {
            var name = LockName(c.Database);
            var seconds = Math.Max(0, (int)Math.Ceiling(wait.TotalSeconds));
            var got = await c.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT GET_LOCK(@name, @seconds)", new { name, seconds },
                commandTimeout: seconds + 30, cancellationToken: ct));
            if (got == 1) return new Held(c, name);
        }
        catch
        {
            await c.DisposeAsync();
            throw;
        }

        await c.DisposeAsync();
        return null;
    }

    /// <summary>Holds the connection the lock belongs to (GET_LOCK is per session) until disposed.</summary>
    private sealed class Held(MySqlConnection connection, string name) : IAsyncDisposable
    {
        private int _released;

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _released, 1) == 1) return;
            try
            {
                await connection.ExecuteScalarAsync<long?>(new CommandDefinition("SELECT RELEASE_LOCK(@name)", new { name }));
            }
            catch (MySqlException)
            {
                // A broken session has already lost its locks; closing the connection is all that is left to do.
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }

    private sealed class PinRow
    {
        public string Value { get; set; } = "";
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }

    public async Task<PublicationPin?> GetPinAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var row = await c.QuerySingleOrDefaultAsync<PinRow>(new CommandDefinition(
            "SELECT Value, UpdatedAt, UpdatedBy FROM SystemSettings WHERE `Key` = @key", new { key = PinKey }, cancellationToken: ct));
        if (row is null) return null;
        if (long.TryParse(row.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id > 0)
            return new PublicationPin(id, new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc)), row.UpdatedBy);

        // Not a publication id (edited by hand in the settings list): it pins nothing, so remove it.
        await c.ExecuteAsync(new CommandDefinition("DELETE FROM SystemSettings WHERE `Key` = @key AND Value = @value",
            new { key = PinKey, value = row.Value }, cancellationToken: ct));
        return null;
    }

    public async Task SetPinAsync(PublicationPin pin, CancellationToken ct)
    {
        var by = pin.PinnedBy is { Length: > 100 } b ? b[..100] : pin.PinnedBy;
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO SystemSettings (`Key`, Value, Version, UpdatedAt, UpdatedBy) VALUES (@key, @value, 1, @at, @by)
            ON DUPLICATE KEY UPDATE Value = @value, Version = Version + 1, UpdatedAt = @at, UpdatedBy = @by
            """, new { key = PinKey, value = pin.PublicationId.ToString(CultureInfo.InvariantCulture), at = pin.PinnedAt.UtcDateTime, by },
            cancellationToken: ct));
    }

    public async Task<bool> ClearPinAsync(long publicationId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition("DELETE FROM SystemSettings WHERE `Key` = @key AND Value = @value",
            new { key = PinKey, value = publicationId.ToString(CultureInfo.InvariantCulture) }, cancellationToken: ct)) > 0;
    }

    private sealed class ModerationRow
    {
        public DateTime At { get; set; }
        public string Action { get; set; } = "";
        public string TargetType { get; set; } = "";
        public long TargetId { get; set; }
    }

    private sealed class SourceRow
    {
        public long Id { get; set; }
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";
        public string? Visibility { get; set; }

        public bool Publishable =>
            Enum.TryParse<SourceStatus>(Status, out var status) && Enum.TryParse<TrustState>(TrustState, out var trust)
            && Enum.TryParse<RightsState>(RightsState, out var rights) && Enum.TryParse<SourceVisibility>(Visibility, out var visibility)
            && PublicationPolicy.SourceIsPublishable(status, trust, rights, visibility);
    }

    public async Task<string?> RevokedSinceAsync(PublicationRecord publication, CancellationToken ct)
    {
        var since = publication.CreatedAt.UtcDateTime;
        await using var c = await db.OpenAsync(ct);
        var moderation = await c.QueryFirstOrDefaultAsync<ModerationRow>(new CommandDefinition("""
            SELECT At, Action, TargetType, TargetId FROM ModerationActions
            WHERE Action IN @actions AND ReversedAt IS NULL AND At >= @since
            ORDER BY At DESC, Id DESC LIMIT 1
            """, new { actions = RevokingActions.ToArray(), since }, cancellationToken: ct));
        if (moderation is not null)
            return $"a {moderation.Action} of {moderation.TargetType} {moderation.TargetId} was recorded at {Iso(moderation.At)}, after the generation was built at {Iso(since)}.";

        var ids = SourceIds(publication.Generation);
        if (ids is null) return $"its {PublicationService.SourcesFile} is missing or unreadable, so its sources cannot be checked.";
        var found = new Dictionary<long, SourceRow>();
        foreach (var chunk in ids.Chunk(IdsPerQuery))
            foreach (var row in await c.QueryAsync<SourceRow>(new CommandDefinition(
                         "SELECT Id, Status, TrustState, RightsState, Visibility FROM Sources WHERE Id IN @ids", new { ids = chunk }, cancellationToken: ct)))
                found[row.Id] = row;
        foreach (var id in ids)
        {
            if (!found.TryGetValue(id, out var source)) return $"source {id} it was built with no longer exists.";
            if (!source.Publishable)
                return $"source {id} it was built with is no longer publishable (status {source.Status}, trust {source.TrustState}, rights {source.RightsState}, visibility {source.Visibility ?? "unknown"}).";
        }

        return null;
    }

    /// <summary>The ids in the generation's sources.json (the sources publishable when it was built), or null when the
    /// file is missing or not one.</summary>
    private List<long>? SourceIds(string generation)
    {
        var path = store.Resolve(generation, PublicationService.SourcesFile);
        if (path is null) return null;
        try
        {
            using var input = File.OpenRead(path);
            using var doc = JsonDocument.Parse(input);
            if (!doc.RootElement.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Array) return null;
            var ids = new List<long>(sources.GetArrayLength());
            foreach (var s in sources.EnumerateArray())
            {
                if (!s.TryGetProperty("id", out var id) || !id.TryGetInt64(out var value)) return null;
                ids.Add(value);
            }

            return ids;
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string Iso(DateTime utc) => DateTime.SpecifyKind(utc, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
