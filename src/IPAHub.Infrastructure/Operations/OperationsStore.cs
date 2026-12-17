using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;

namespace IPAHub.Infrastructure.Operations;

public sealed record ExistingJob(string IdempotencyKey, JobState State, DateTimeOffset DueAt);

/// <summary>
/// Small shared reads for the periodic enqueuers. <c>IJobQueue.EnqueueAsync</c> re-arms finished jobs with the same key,
/// so every scheduled task first looks at what already exists and decides itself whether something is due.
/// </summary>
public sealed class OperationsStore(Db db, IConfiguration config)
{
    public async Task<IReadOnlyDictionary<string, ExistingJob>> FindJobsAsync(IReadOnlyCollection<string> keys, CancellationToken ct)
    {
        var result = new Dictionary<string, ExistingJob>(StringComparer.Ordinal);
        if (keys.Count == 0) return result;
        await using var c = await db.OpenAsync(ct);
        foreach (var chunk in keys.Distinct().Chunk(500))
        {
            var rows = await c.QueryAsync<(string Key, string State, DateTime DueAt)>(new CommandDefinition(
                "SELECT IdempotencyKey, State, DueAt FROM ScheduledJobs WHERE IdempotencyKey IN @chunk", new { chunk }, cancellationToken: ct));
            foreach (var r in rows)
                result[r.Key] = new ExistingJob(r.Key, EnumText.Parse<JobState>(r.State), SourceRepository.Utc(r.DueAt)!.Value);
        }

        return result;
    }

    public async Task<bool> JobExistsAsync(string key, CancellationToken ct) => (await FindJobsAsync([key], ct)).ContainsKey(key);

    public async Task<int> CountLiveJobsAsync(JobType type, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COUNT(*) FROM ScheduledJobs WHERE JobType = @type AND State IN ('Pending','Leased')", new { type = type.ToString() },
            cancellationToken: ct));
    }

    public static bool IsLive(JobState s) => s is JobState.Pending or JobState.Leased;

    /// <summary>A runtime setting: the SystemSettings row (editable by the owner in the admin UI) wins over
    /// configuration, which wins over <paramref name="fallback"/>.</summary>
    public async Task<string?> SettingAsync(string key, string? fallback, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        var stored = await c.ExecuteScalarAsync<string?>(new CommandDefinition(
            "SELECT Value FROM SystemSettings WHERE `Key` = @key", new { key }, cancellationToken: ct));
        return stored ?? config[key] ?? fallback;
    }

    public async Task<bool> BoolSettingAsync(string key, bool fallback, CancellationToken ct) =>
        bool.TryParse(await SettingAsync(key, null, ct), out var b) ? b : fallback;

    public async Task<int> IntSettingAsync(string key, int fallback, CancellationToken ct) =>
        int.TryParse(await SettingAsync(key, null, ct), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture,
            out var i) ? i : fallback;
}
