using System.Text.Json;
using Dapper;
using IPAHub.Application.Ports;

namespace IPAHub.Infrastructure.Persistence;

/// <summary>Append-only audit trail (spec §12, §13). Before/after values are redacted by the caller; this class caps size.</summary>
public sealed class AuditLog(Db db) : IAuditLog
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task WriteAsync(AuditEntry e, DateTimeOffset now, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition("""
            INSERT INTO AuditLogs (At, ActorUserId, ActorName, Action, TargetType, TargetId, Reason, BeforeJson, AfterJson, CorrelationId)
            VALUES (@At, @ActorUserId, @ActorName, @Action, @TargetType, @TargetId, @Reason, @Before, @After, @CorrelationId)
            """, new
        {
            At = now.UtcDateTime,
            e.ActorUserId,
            ActorName = SourceRepository.Cap(e.ActorName, 100),
            Action = SourceRepository.Cap(e.Action, 100),
            TargetType = SourceRepository.Cap(e.TargetType, 64),
            TargetId = SourceRepository.Cap(e.TargetId, 64),
            Reason = SourceRepository.Cap(e.Reason, 1000),
            Before = ToJson(e.Before),
            After = ToJson(e.After),
            CorrelationId = SourceRepository.Cap(e.CorrelationId, 64),
        }, cancellationToken: ct));
    }

    private static string? ToJson(object? o)
    {
        if (o is null) return null;
        var s = JsonSerializer.Serialize(o, Json);
        return s.Length > 16_000 ? JsonSerializer.Serialize(new { truncated = true, length = s.Length }, Json) : s;
    }
}
