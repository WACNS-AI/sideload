using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.IntegrationTests.Persistence;

/// <summary>
/// What the scheduler reads from the database: due sources (a dead or cancelled fetch job must not hold a place in the
/// page) and the catalog dirty flag (a change during a publication restarts the coalescing window).
/// </summary>
public sealed class SchedulingStateTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));

    private async Task<long> DueSourceAsync(SourceRepository repo, string name, TrustState trust = TrustState.Unreviewed) =>
        await repo.InsertAsync(new SourceRecord
        {
            Name = name,
            CanonicalUrl = $"https://due.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = SourceStatus.Active,
            TrustState = trust,
            RightsState = RightsState.Permitted,
            ActivityTier = ActivityTier.Normal,
            NextRunAt = _clock.GetUtcNow().AddHours(-1),
            CreatedAt = _clock.GetUtcNow().AddDays(-1),
        }, CancellationToken.None);

    private async Task FetchJobAsync(long sourceId, string state)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("""
            INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, Priority, DueAt, Attempts, MaxAttempts, CreatedAt, UpdatedAt)
            VALUES ('FetchSource', @sourceId, @key, @state, 100, @now, 5, 5, @now, @now)
            """, new { sourceId, key = SourceRepository.FetchJobKeyPrefix + sourceId, state, now });
    }

    [MySqlFact]
    public async Task Sources_with_a_dead_or_cancelled_fetch_job_do_not_starve_the_other_due_sources()
    {
        var repo = new SourceRepository(db.Db);
        // Publisher-verified sources sort first: without the filter they would fill the whole page.
        var blocked = new List<long>();
        for (var i = 0; i < 4; i++)
        {
            var id = await DueSourceAsync(repo, $"Dead {i}", TrustState.PublisherVerified);
            await FetchJobAsync(id, i % 2 == 0 ? nameof(JobState.Dead) : nameof(JobState.Cancelled));
            blocked.Add(id);
        }

        var failing = await DueSourceAsync(repo, "Failed, retrying");
        await FetchJobAsync(failing, nameof(JobState.Failed));
        var healthy = await DueSourceAsync(repo, "Healthy");

        var due = await repo.ListDueAsync(_clock.GetUtcNow(), 2, CancellationToken.None);

        Assert.Equal(new[] { failing, healthy }.Order(), due.Select(d => d.Id).Order());
        Assert.DoesNotContain(due, d => blocked.Contains(d.Id));

        // An operator retry (the job back to Pending) makes the source due again.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
            await c.ExecuteAsync("UPDATE ScheduledJobs SET State = 'Pending' WHERE IdempotencyKey = @key",
                new { key = SourceRepository.FetchJobKeyPrefix + blocked[0] });
        Assert.Contains(await repo.ListDueAsync(_clock.GetUtcNow(), 10, CancellationToken.None), d => d.Id == blocked[0]);
    }

    [MySqlFact]
    public async Task Change_during_a_publication_restarts_the_coalescing_window_instead_of_keeping_the_old_dirty_time()
    {
        var reader = new CatalogReader(db.Db, Options.Create(new CatalogOptions()), _clock);
        var dirtyAt = _clock.GetUtcNow();
        await reader.MarkDirtyAsync(dirtyAt, CancellationToken.None);
        var (published, since) = await reader.GetAsync(CancellationToken.None);
        Assert.Equal(dirtyAt, since);

        // A change lands while the publication of `published` runs; the publication ends three minutes later.
        _clock.Advance(TimeSpan.FromMinutes(1));
        await reader.MarkDirtyAsync(_clock.GetUtcNow(), CancellationToken.None);
        _clock.Advance(TimeSpan.FromMinutes(2));
        await reader.ClearDirtyAsync(published, CancellationToken.None);

        var (revision, stillDirty) = await reader.GetAsync(CancellationToken.None);
        Assert.Equal(published + 1, revision);
        Assert.Equal(_clock.GetUtcNow(), stillDirty);

        // Publishing the current revision clears it.
        await reader.ClearDirtyAsync(revision, CancellationToken.None);
        Assert.Null((await reader.GetAsync(CancellationToken.None)).DirtySince);

        // Clearing an old revision when the catalog is clean does not make it dirty.
        await reader.ClearDirtyAsync(published, CancellationToken.None);
        Assert.Null((await reader.GetAsync(CancellationToken.None)).DirtySince);
    }
}
