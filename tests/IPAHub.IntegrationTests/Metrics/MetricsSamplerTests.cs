using System.Diagnostics.Metrics;
using Dapper;
using IPAHub.Infrastructure.Operations;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.IntegrationTests.Operations;
using Microsoft.Extensions.DependencyInjection;
using MySqlConnector;

namespace IPAHub.IntegrationTests.Metrics;

/// <summary>
/// <see cref="MetricsSampler"/> and <see cref="BackupMetrics"/> against a migrated database of their own (backup and
/// publication state is global), and <see cref="DbPoolMetrics.Shared"/> against real MySqlConnector pools.
/// </summary>
public sealed class MetricsSamplerTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 18, 9, 0, 0, TimeSpan.Zero);
    private readonly ServiceProvider _services = new ServiceCollection().AddMetrics().BuildServiceProvider();

    public void Dispose() => _services.Dispose();

    private async Task Exec(string sql, object? p = null)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync(sql, p);
    }

    /// <summary>All sampler scenarios run in one test because the sampler reads the whole database.</summary>
    [MySqlFact]
    public async Task Sampler_reports_fetch_bytes_publication_size_and_files_and_backup_state()
    {
        using var metrics = new OperationsMetrics(_services.GetRequiredService<IMeterFactory>());
        using var sampler = new MetricsSampler(db.Db, metrics, new FakeDisk(40));
        var bytes = new List<(long Value, string? Outcome)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, l) =>
        {
            if (ReferenceEquals(i, metrics.SourceFetchBytes)) l.EnableMeasurementEvents(i);
        };
        listener.SetMeasurementEventCallback<long>((_, v, tags, _) =>
        {
            string? outcome = null;
            foreach (var t in tags)
                if (t.Key == "outcome") outcome = t.Value as string;
            bytes.Add((v, outcome));
        });
        listener.Start();

        // Empty database: nothing current, no backups.
        await sampler.SampleAsync(Now, CancellationToken.None);
        var empty = metrics.Snapshot!;
        Assert.Null(empty.PublicationAgeSeconds);
        Assert.Null(empty.PublicationBytes);
        Assert.Null(empty.PublicationFiles);
        Assert.Null(empty.BackupAgeSeconds);
        Assert.Null(empty.LatestBackupFailed);
        Assert.Null(empty.LatestRestoreDrillFailed);

        // Fetches after the watermark: bytes are counted by outcome; an unknown size is not counted as zero.
        var source = await OpsTestData.SourceAsync(db.Db, Now);
        await Exec("""
            INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, Result, Bytes) VALUES
              (@source, @t, 100, 'Changed', 5000), (@source, @t, 100, 'Changed', 1500), (@source, @t, 50, 'Unchanged', NULL)
            """, new { source, t = Now.UtcDateTime });

        // A current publication with two files, and an older superseded one that must not be counted.
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            var old = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Publications (CatalogRevision, State, Generation, TotalBytes, CreatedAt, CompletedAt) VALUES (1, 'Superseded', @g, 999, @t, @t);
                SELECT LAST_INSERT_ID();
                """, new { g = Guid.NewGuid().ToString("N"), t = Now.UtcDateTime.AddHours(-5) });
            var current = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Publications (CatalogRevision, State, Generation, TotalBytes, CreatedAt, CompletedAt) VALUES (2, 'Current', @g, 3072, @t, @t);
                SELECT LAST_INSERT_ID();
                """, new { g = Guid.NewGuid().ToString("N"), t = Now.UtcDateTime.AddMinutes(-30) });
            foreach (var (pub, path, size) in new[] { (old, "old.json", 999L), (current, "repo.json", 2048L), (current, "esign.json", 1024L) })
                await c.ExecuteAsync("""
                    INSERT INTO PublicationFiles (PublicationId, Path, Format, FilterKey, SizeBytes, Sha256, EntryCount)
                    VALUES (@pub, @path, 'AltStore', 'all', @size, @sha, 1)
                    """, new { pub, path, size, sha = new string('a', 64) });
        }

        // Backups: an older success, then a failed attempt; the success's restore drill failed.
        await Exec("""
            INSERT INTO BackupHistory (StartedAt, FinishedAt, State, StorageKey, RestoreTestedAt, RestoreStatus)
            VALUES (@s, @f, 'Succeeded', 'sideload-a.sql.gz', @drill, 'Failed');
            INSERT INTO BackupHistory (StartedAt, FinishedAt, State, StorageKey) VALUES (@failedAt, @failedAt, 'Failed', NULL);
            """, new
        {
            s = Now.UtcDateTime.AddHours(-3).AddMinutes(-5), f = Now.UtcDateTime.AddHours(-3), drill = Now.UtcDateTime.AddHours(-2),
            failedAt = Now.UtcDateTime.AddHours(-1),
        });

        await sampler.SampleAsync(Now, CancellationToken.None);
        var s = metrics.Snapshot!;
        Assert.Equal(1800, s.PublicationAgeSeconds);
        Assert.Equal(3072, s.PublicationBytes);
        Assert.Equal(2, s.PublicationFiles);
        Assert.Equal(3 * 3600, s.BackupAgeSeconds);
        Assert.True(s.LatestBackupFailed);
        Assert.True(s.LatestRestoreDrillFailed);
        Assert.Equal([(5000L, "Changed"), (1500L, "Changed")], bytes);

        // The health check sees both failures right away, although the last success is only 3 h old.
        var conditions = await BackupMetrics.FailureConditionsAsync(db.Db, CancellationToken.None);
        Assert.Equal([BackupMetrics.BackupKey, BackupMetrics.DrillKey], conditions.Select(c => c.DedupKey));

        // A newer success clears the backup failure (and resets the age); a newer passed drill clears the drill failure.
        await Exec("""
            INSERT INTO BackupHistory (StartedAt, FinishedAt, State, StorageKey, RestoreTestedAt, RestoreStatus)
            VALUES (@t, @t, 'Succeeded', 'sideload-b.sql.gz', NULL, NULL)
            """, new { t = Now.UtcDateTime.AddMinutes(-10) });
        Assert.Equal([BackupMetrics.DrillKey], (await BackupMetrics.FailureConditionsAsync(db.Db, CancellationToken.None)).Select(c => c.DedupKey));
        await Exec("UPDATE BackupHistory SET RestoreTestedAt = @t, RestoreStatus = 'Passed' WHERE StorageKey = 'sideload-b.sql.gz'",
            new { t = Now.UtcDateTime.AddMinutes(-5) });
        Assert.Empty(await BackupMetrics.FailureConditionsAsync(db.Db, CancellationToken.None));

        bytes.Clear();
        await sampler.SampleAsync(Now, CancellationToken.None);
        s = metrics.Snapshot!;
        Assert.Equal(600, s.BackupAgeSeconds);
        Assert.False(s.LatestBackupFailed);
        Assert.False(s.LatestRestoreDrillFailed);
        Assert.Empty(bytes); // already counted fetches are not counted again
    }

    [MySqlFact]
    public async Task Shared_pool_listener_mirrors_a_real_mysqlconnector_pool()
    {
        // A pool of its own: MySqlConnector names a pool after its Application Name when one is set.
        var name = "ipahub-pool-test-" + Guid.NewGuid().ToString("N")[..8];
        var cs = new MySqlConnectionStringBuilder(db.ConnectionString) { ApplicationName = name, MaximumPoolSize = 7, Pooling = true }.ConnectionString;
        try
        {
            await using (var c = new MySqlConnection(cs))
            {
                await c.OpenAsync();
                var open = DbPoolMetrics.Shared.ForPool(name);
                Assert.NotNull(open);
                Assert.Equal(1, open.Value.Used);
                Assert.Equal(0, open.Value.Idle);
                Assert.True(DbPoolMetrics.Shared.Sample().Max >= 7);
            }

            var returned = DbPoolMetrics.Shared.ForPool(name)!.Value;
            Assert.Equal(0, returned.Used);
            Assert.Equal(1, returned.Idle);
        }
        finally
        {
            await using var pooled = new MySqlConnection(cs);
            await MySqlConnection.ClearPoolAsync(pooled);
        }
    }
}
