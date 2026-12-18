using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Dapper;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.AspNetCore.Mvc.Testing;

namespace IPAHub.IntegrationTests.Admin;

/// <summary>Direct-SQL seeding and inspection for admin API tests. Every test uses its own unique bundle ids and URLs
/// because a test class shares one database.</summary>
internal static class AdminTestData
{
    public const string Base = "/api/v1/admin";

    public static string Unique(string prefix) => prefix + Guid.NewGuid().ToString("N")[..12];

    public static HttpClient Client(WebApplicationFactory<Program> factory, string user, params string[] roles)
    {
        var c = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        c.DefaultRequestHeaders.Add("X-Test-User", user);
        c.DefaultRequestHeaders.Add("X-Test-Roles", string.Join(',', roles));
        return c;
    }

    public static async Task<long> SourceAsync(Db db, SourceStatus status = SourceStatus.Active, RightsState rights = RightsState.Permitted,
        TrustState trust = TrustState.Unreviewed, string? url = null)
    {
        url ??= $"https://src.example.com/{Guid.NewGuid():N}.json";
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, CreatedAt, UpdatedAt)
            VALUES ('Seeded', @url, @hash, 'AltStore', @status, @trust, @rights, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { url, hash = UrlCanonicalizer.Hash(url), status = status.ToString(), trust = trust.ToString(), rights = rights.ToString() });
    }

    public static async Task<long> AppAsync(Db db, string bundle, string name = "Seeded App")
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Applications (CanonicalBundleId, Name, Category, CreatedAt, UpdatedAt)
            VALUES (@bundle, @name, 'Games', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { bundle, name });
    }

    public static async Task<long> VariantAsync(Db db, long appId, string key)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Variants (ApplicationId, VariantKey, Label, ModificationType, ProvenanceState, CreatedAt, UpdatedAt)
            VALUES (@appId, @key, @key, 'Original', 'Unverified', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { appId, key });
    }

    /// <summary>Adds a version observed by <paramref name="sourceId"/> with one download link. Returns (versionId, linkId).</summary>
    public static async Task<(long VersionId, long LinkId)> ObservationAsync(Db db, long variantId, long sourceId, string version,
        Eligibility eligibility = Eligibility.Eligible)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        var versionId = await c.ExecuteScalarAsync<long>("""
            INSERT INTO Versions (VariantId, VersionRaw, BuildRaw, ReleaseDate, FirstSeenAt, LastSeenAt)
            VALUES (@variantId, @version, '', '2026-11-20', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { variantId, version });
        await c.ExecuteAsync("""
            INSERT INTO VersionSources (VersionId, SourceId, ExternalEntryId, FirstSeenAt, LastSeenAt, Eligibility)
            VALUES (@versionId, @sourceId, '', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6), @elig)
            """, new { versionId, sourceId, elig = eligibility.ToString() });
        var url = $"https://dl.example.com/{Guid.NewGuid():N}.ipa?token=secret-signature";
        var linkId = await c.ExecuteScalarAsync<long>("""
            INSERT INTO DownloadLinks (VersionId, SourceId, Url, UrlHash, SizeBytes, State, RightsState, FirstSeenAt, LastSeenAt)
            VALUES (@versionId, @sourceId, @url, @hash, 1000, 'Available', 'Unknown', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { versionId, sourceId, url, hash = UrlCanonicalizer.Hash(url) });
        return (versionId, linkId);
    }

    /// <summary>A published-eligible listing: Active, Permitted source; app → variant → version → link.</summary>
    public static async Task<(long SourceId, long AppId, long VariantId, long VersionId, long LinkId)> ListingAsync(Db db, string bundle)
    {
        var sourceId = await SourceAsync(db);
        var appId = await AppAsync(db, bundle, "App " + bundle);
        var variantId = await VariantAsync(db, appId, "default");
        var (versionId, linkId) = await ObservationAsync(db, variantId, sourceId, "1.0");
        return (sourceId, appId, variantId, versionId, linkId);
    }

    public static async Task<long> CandidateAsync(Db db, string url, CandidateState state = CandidateState.PendingReview, string? detectedName = "Detected")
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO DiscoveryCandidates (Url, UrlHash, State, DetectedFormat, DetectedName, FirstSeenAt, LastSeenAt)
            VALUES (@url, @hash, @state, 'AltStore', @detectedName, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { url, hash = UrlCanonicalizer.Hash(url), state = state.ToString(), detectedName });
    }

    public static async Task<long> JobAsync(Db db, JobState state, string key, int attempts = 0)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO ScheduledJobs (JobType, EntityId, IdempotencyKey, State, Priority, DueAt, LeaseOwner, LeaseExpiresAt, Attempts, MaxAttempts,
              LastError, CreatedAt, UpdatedAt)
            VALUES ('FetchSource', NULL, @key, @state, 100, UTC_TIMESTAMP(6) + INTERVAL 1 HOUR,
              IF(@state = 'Leased', 'worker-1', NULL), IF(@state = 'Leased', UTC_TIMESTAMP(6) + INTERVAL 5 MINUTE, NULL), @attempts, 5,
              IF(@state = 'Dead', 'boom', NULL), UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { key, state = state.ToString(), attempts });
    }

    public static async Task<T> ScalarAsync<T>(Db db, string sql, object? args = null)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        return (await c.ExecuteScalarAsync<T>(sql, args))!;
    }

    public static async Task<string> EligibilityAsync(Db db, long versionId) =>
        await ScalarAsync<string>(db, "SELECT Eligibility FROM VersionSources WHERE VersionId = @versionId", new { versionId });

    public static async Task<(string State, int Priority, DateTime DueAt)?> JobByKeyAsync(Db db, string key)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        var rows = (await c.QueryAsync<(string, int, DateTime)>("SELECT State, Priority, DueAt FROM ScheduledJobs WHERE IdempotencyKey = @key",
            new { key })).ToList();
        return rows.Count == 0 ? null : rows[0];
    }

    public static async Task<DateTime?> DirtySinceAsync(Db db) => await ScalarAsync<DateTime?>(db, "SELECT DirtySince FROM CatalogState WHERE Id = 1");

    public static async Task ClearDirtyAsync(Db db)
    {
        await using var c = await db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
    }

    public static async Task<int> AuditCountAsync(Db db, string action, string targetId) =>
        await ScalarAsync<int>(db, "SELECT COUNT(*) FROM AuditLogs WHERE Action = @action AND TargetId = @targetId", new { action, targetId });

    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected} but got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public static async Task AssertProblemAsync(this HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == expected, $"Expected {(int)expected} but got {(int)response.StatusCode}: {body}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    public static Task<HttpResponseMessage> PostJson(this HttpClient c, string path, object body) => c.PostAsJsonAsync(Base + path, body);

    public static Task<HttpResponseMessage> PatchJson(this HttpClient c, string path, object body) => c.PatchAsJsonAsync(Base + path, body);
    public static Task<HttpResponseMessage> PutJson(this HttpClient c, string path, object body) => c.PutAsJsonAsync(Base + path, body);

    public static Task<HttpResponseMessage> Get(this HttpClient c, string path) => c.GetAsync(Base + path);
}
