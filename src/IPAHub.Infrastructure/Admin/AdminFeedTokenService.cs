using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>
/// The private feed token of an unlisted source (design section 7): created or rotated by the owner, revoked by an
/// operator. Only the SHA-256 of the token and its display prefix are stored. The token itself exists only in the answer
/// of <see cref="CreateAsync"/>: never in the audit row, a log line, an exception or any other answer. A rotation replaces
/// the hash in one statement, so the old URL is dead when the call returns.
/// </summary>
public sealed class AdminFeedTokenService(Db db, IAuditLog audit, IOptions<PublicationOptions> publication, TimeProvider clock)
{
    public const string CreateAction = "source.feed_token.create";
    public const string RotateAction = "source.feed_token.rotate";
    public const string RevokeAction = "source.feed_token.revoke";

    public const string OnlyUnlisted = "Only an unlisted source can have a private feed.";

    public static string NoToken(long id) => $"Source {id} has no private feed token.";

    public static string NotFound(long id) => $"Source {id} not found.";

    /// <summary>
    /// Creates the source's private feed token, or replaces the one it has (rotation). The source must be Unlisted; it does
    /// not have to meet the rights rule (its feed answers 404 until it does). The answer carries the token and the feed
    /// URL of every installer, once.
    /// </summary>
    public async Task<AdminResult<PrivateFeedCreatedDto>> CreateAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<PrivateFeedCreatedDto>.Invalid(reasonError);

        // The stored creation time is DATETIME(6): the answer carries exactly what the admin views will show.
        var now = TruncateToMicroseconds(clock.GetUtcNow());
        PrivateFeedToken.Generated generated;
        bool rotated;
        try
        {
            (generated, rotated) = await db.InTransactionAsync(async (c, tx) =>
            {
                var source = await LockAsync(c, tx, id, ct);
                if (source.Visibility != SourceVisibility.Unlisted) throw AdminRejection.Conflict(OnlyUnlisted);
                var hadToken = await HasTokenAsync(c, tx, id, ct);

                var token = PrivateFeedToken.Generate();
                await SourceRepository.SetFeedTokenAsync(c, tx, id, token.Hash, token.Prefix, now.UtcDateTime, ct);
                await audit.AuditAsync(c, tx, actor, hadToken ? RotateAction : CreateAction, "Source", Id(id), reason!,
                    hadToken ? TokenView(source.FeedTokenPrefix, source.FeedTokenCreatedAt) : null, TokenView(token.Prefix, now), now);
                return (token, hadToken);
            }, ct);
        }
        catch (AdminRejection r)
        {
            return r.ToResult<PrivateFeedCreatedDto>();
        }

        var feeds = PrivateFeedRoutes.Links(publication.Value.BaseUrl, generated.Token)
            .Select(l => new PrivateFeedLinkDto(l.Installer, l.Url, l.AddLink))
            .ToList();
        return AdminResult<PrivateFeedCreatedDto>.Ok(new PrivateFeedCreatedDto(id, generated.Token, generated.Prefix, now, rotated, feeds));
    }

    /// <summary>Revokes the source's private feed token: its URLs answer 404 from the commit on.</summary>
    public async Task<AdminResult<AdminSourceDto>> RevokeAsync(long id, string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<AdminSourceDto>.Invalid(reasonError);
        var now = clock.GetUtcNow();
        try
        {
            var (after, settings) = await db.InTransactionAsync(async (c, tx) =>
            {
                var before = await LockAsync(c, tx, id, ct);
                if (!await SourceRepository.ClearFeedTokenAsync(c, tx, id, now.UtcDateTime, ct)) throw AdminRejection.Conflict(NoToken(id));
                await audit.AuditAsync(c, tx, actor, RevokeAction, "Source", Id(id), reason!,
                    TokenView(before.FeedTokenPrefix, before.FeedTokenCreatedAt), null, now);
                var source = await ReadAsync(c, tx, id, ct);
                return (source, await AdminSupport.SettingsJsonAsync(c, id, tx, ct));
            }, ct);
            return AdminResult<AdminSourceDto>.Ok(AdminSupport.ToDto(after, settings));
        }
        catch (AdminRejection r)
        {
            return r.ToResult<AdminSourceDto>();
        }
    }

    /// <summary>What the audit records of a token: its display prefix and creation time, never the token, its hash or a
    /// feed URL.</summary>
    public static object TokenView(string? prefix, DateTimeOffset? createdAt) => new { Prefix = prefix, CreatedAt = createdAt };

    /// <summary><paramref name="t"/> without the sub-microsecond ticks a DATETIME(6) column cannot hold.</summary>
    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset t) => t.AddTicks(-(t.UtcTicks % 10));

    private static async Task<SourceRecord> LockAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        (await c.QuerySingleOrDefaultAsync<SourceRepository.Row>(new CommandDefinition(
            $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id = @id FOR UPDATE", new { id }, tx, cancellationToken: ct)))?.ToRecord()
        ?? throw AdminRejection.NotFound(NotFound(id));

    private static async Task<SourceRecord> ReadAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        (await c.QuerySingleAsync<SourceRepository.Row>(new CommandDefinition(
            $"SELECT {SourceRepository.Columns} FROM Sources WHERE Id = @id", new { id }, tx, cancellationToken: ct))).ToRecord();

    /// <summary>Whether a token is active. The hash is compared in SQL only, never read back.</summary>
    private static async Task<bool> HasTokenAsync(MySqlConnection c, MySqlTransaction tx, long id, CancellationToken ct) =>
        await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT FeedTokenHash IS NOT NULL FROM Sources WHERE Id = @id", new { id }, tx, cancellationToken: ct));

    private static string Id(long id) => id.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
