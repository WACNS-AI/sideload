using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using MySqlConnector;

namespace IPAHub.Infrastructure.Admin;

/// <summary>Small helpers shared by the admin services.</summary>
internal static class AdminSupport
{
    /// <summary>MySQL ER_DUP_ENTRY.</summary>
    public static bool IsDuplicateKey(MySqlException ex) => ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry;

    public static async Task<long> CatalogRevisionAsync(MySqlConnection c, CancellationToken ct) =>
        await c.ExecuteScalarAsync<long>(new CommandDefinition("SELECT Revision FROM CatalogState WHERE Id = 1", cancellationToken: ct));

    public static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    public static DateTimeOffset? Utc(DateTime? d) => d is { } v ? Utc(v) : null;

    /// <summary>Writes the audit row after the change committed. Not cancellable: a committed change is always audited.</summary>
    public static Task AuditAsync(this IAuditLog audit, AdminActor actor, string action, string targetType, string? targetId, string reason,
        object? before, object? after, DateTimeOffset now) =>
        audit.WriteAsync(new AuditEntry(actor.Name, actor.UserId, action, targetType, targetId, reason.Trim(), before, after, actor.CorrelationId), now,
            CancellationToken.None);

    /// <summary>Audit-safe view of a source: URLs are redacted (spec §14: never log signed query strings).</summary>
    public static object AuditView(SourceRecord s) => new
    {
        s.Name,
        Url = UrlCanonicalizer.Redact(s.CanonicalUrl),
        Status = s.Status.ToString(),
        Trust = s.TrustState.ToString(),
        Rights = s.RightsState.ToString(),
        s.RightsEvidence,
        Format = s.Format.ToString(),
        s.PollOverrideMinutes,
    };

    public static AdminSourceDto ToDto(SourceRecord s) => new(
        s.Id,
        s.Name,
        UrlCanonicalizer.Redact(s.CanonicalUrl),
        s.Format.ToString(),
        s.Status.ToString(),
        s.TrustState.ToString(),
        s.RightsState.ToString(),
        s.RightsEvidence,
        s.ActivityTier.ToString(),
        s.PollOverrideMinutes,
        s.NextRunAt,
        s.LastFetchAt,
        s.LastSuccessAt,
        s.LastChangedAt,
        s.ConsecutiveFailures,
        s.EntryCount,
        s.QualityScore,
        s.CreatedAt);
}
