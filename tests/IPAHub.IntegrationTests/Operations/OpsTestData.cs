using System.Text;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;

namespace IPAHub.IntegrationTests.Operations;

/// <summary>Direct inserts for operations tests. Every value is parameterized; every URL is unique per call.</summary>
internal static class OpsTestData
{
    public static string UniqueUrl(string host = "src.example.com") => $"https://{host}/{Guid.NewGuid():N}.json";

    public static async Task<long> SourceAsync(Db db, DateTimeOffset now, string? url = null, SourceStatus status = SourceStatus.Active,
        RightsState rights = RightsState.Permitted, long? parentId = null, int failures = 0, DateTimeOffset? lastSuccess = null)
    {
        url ??= UniqueUrl();
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, ParentSourceId, ActivityTier,
              ConsecutiveFailures, LastSuccessAt, CreatedAt, UpdatedAt)
            VALUES ('Test source', @url, @hash, 'AltStore', @status, 'Unreviewed', @rights, @parentId, 'Normal', @failures, @lastSuccess, @now, @now);
            SELECT LAST_INSERT_ID();
            """, new
        {
            url,
            hash = UrlCanonicalizer.Hash(url),
            status = status.ToString(),
            rights = rights.ToString(),
            parentId,
            failures,
            lastSuccess = lastSuccess?.UtcDateTime,
            now = now.UtcDateTime,
        });
    }

    /// <summary>Application → variant → version with one VersionSources row. Returns the version id.</summary>
    public static async Task<long> ListingAsync(Db db, long sourceId, DateTimeOffset now, bool complete = true, DateTimeOffset? absentSince = null,
        Eligibility eligibility = Eligibility.Eligible)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        var bundle = "com.ops." + Guid.NewGuid().ToString("N")[..12];
        long? devId = null;
        if (complete)
            devId = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Developers (Name, NameKey, CreatedAt) VALUES ('Dev', @key, @now); SELECT LAST_INSERT_ID();
                """, new { key = "dev-" + bundle, now = now.UtcDateTime });
        var appId = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Applications (CanonicalBundleId, DeveloperId, Name, IconUrl, CreatedAt, UpdatedAt)
            VALUES (@bundle, @devId, 'App', @icon, @now, @now); SELECT LAST_INSERT_ID();
            """, new { bundle, devId, icon = complete ? "https://img.example.com/i.png" : null, now = now.UtcDateTime });
        var variantId = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Variants (ApplicationId, VariantKey, Label, CreatedAt, UpdatedAt) VALUES (@appId, 'default', 'Default', @now, @now);
            SELECT LAST_INSERT_ID();
            """, new { appId, now = now.UtcDateTime });
        var versionId = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Versions (VariantId, VersionRaw, ReleaseDate, FirstSeenAt, LastSeenAt) VALUES (@variantId, '1.0', @release, @now, @now);
            SELECT LAST_INSERT_ID();
            """, new { variantId, release = complete ? now.UtcDateTime.AddDays(-3) : (DateTime?)null, now = now.UtcDateTime });
        await c.ExecuteAsync("""
            INSERT INTO VersionSources (VersionId, SourceId, ExternalEntryId, FirstSeenAt, LastSeenAt, AbsentSince, Eligibility)
            VALUES (@versionId, @sourceId, '', @now, @now, @absent, @eligibility)
            """, new { versionId, sourceId, now = now.UtcDateTime, absent = absentSince?.UtcDateTime, eligibility = eligibility.ToString() });
        return versionId;
    }

    public static async Task<long> LinkAsync(Db db, long versionId, long sourceId, DateTimeOffset now, LinkState state = LinkState.Unknown,
        long? size = 1000, DateTimeOffset? nextCheckAt = null, DateTimeOffset? lastCheckedAt = null, string? url = null)
    {
        url ??= $"https://dl.example.com/{Guid.NewGuid():N}.ipa";
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO DownloadLinks (VersionId, SourceId, Url, UrlHash, SizeBytes, State, RightsState, NextCheckAt, LastCheckedAt, FirstSeenAt, LastSeenAt)
            VALUES (@versionId, @sourceId, @url, @hash, @size, @state, 'Unknown', @next, @checked, @now, @now);
            SELECT LAST_INSERT_ID();
            """, new
        {
            versionId,
            sourceId,
            url,
            hash = UrlCanonicalizer.Hash(url),
            size,
            state = state.ToString(),
            next = nextCheckAt?.UtcDateTime,
            @checked = lastCheckedAt?.UtcDateTime,
            now = now.UtcDateTime,
        });
    }

    public static async Task FetchAsync(Db db, long sourceId, DateTimeOffset startedAt, FetchOutcome result, int count = 1)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        for (var i = 0; i < count; i++)
            await c.ExecuteAsync("""
                INSERT INTO SourceFetchHistory (SourceId, StartedAt, DurationMs, Result) VALUES (@sourceId, @at, 120, @result)
                """, new { sourceId, at = startedAt.UtcDateTime.AddSeconds(i), result = result.ToString() });
    }

    public static async Task<long> RevisionAsync(Db db)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("SELECT Revision FROM CatalogState WHERE Id = 1");
    }

    public static byte[] Utf8(string s) => Encoding.UTF8.GetBytes(s);
}

internal sealed class FakeDisk(double usedPercent) : IDiskUsageProbe
{
    public double? UsedPercent { get; set; } = usedPercent;

    public DiskUsageSample? Sample() => UsedPercent is { } p ? new DiskUsageSample(10_000, (long)Math.Round(10_000 * (100 - p) / 100)) : null;
}

internal sealed class FakeEnvironment(string name) : IHostEnvironment
{
    public string EnvironmentName { get; set; } = name;
    public string ApplicationName { get; set; } = "IPAHub.Tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

/// <summary>Records calls; responses per URL.</summary>
internal sealed class FakeFetcher : ISafeFetcher
{
    public Func<FetchRequest, FetchResponse> Get { get; set; } = _ => throw new InvalidOperationException("unexpected GET");
    public Func<string, LinkProbeResult> Probe { get; set; } = _ => throw new InvalidOperationException("unexpected probe");
    public List<string> Probed { get; } = [];
    public int Gets { get; private set; }

    public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
    {
        Gets++;
        return Task.FromResult(Get(request));
    }

    public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct)
    {
        lock (Probed) Probed.Add(url);
        return Task.FromResult(Probe(url));
    }

    public static FetchResponse Ok(string json)
    {
        var body = Encoding.UTF8.GetBytes(json);
        return new FetchResponse
        {
            Status = FetchStatus.Ok,
            HttpStatus = 200,
            Body = body,
            BytesRead = body.Length,
            ContentHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body)),
        };
    }

    public static FetchResponse Fail(string code, bool permanent, int? status = null) =>
        new() { Status = FetchStatus.Failed, ErrorCode = code, Permanent = permanent, HttpStatus = status };
}
