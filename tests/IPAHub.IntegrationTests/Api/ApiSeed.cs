using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dapper;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.IntegrationTests.Infrastructure;

namespace IPAHub.IntegrationTests.Api;

/// <summary>Seeds catalog data through the real writers (SourceRepository + CatalogWriter), like ingestion does.</summary>
internal sealed class ApiSeed(MySqlFixture db)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly SourceRepository _sources = new(db.Db);
    private readonly CatalogWriter _writer = new(db.Db);

    /// <summary>A unique lower-case letter/digit token usable as a FULLTEXT word, bundle-ID segment and URL part.</summary>
    public static string Token() => "k" + Guid.NewGuid().ToString("N")[..11];

    public async Task<long> SourceAsync(string name, RightsState rights, SourceStatus status = SourceStatus.Active,
        TrustState trust = TrustState.Unreviewed, decimal? score = null)
    {
        var id = await _sources.InsertAsync(new SourceRecord
        {
            Name = name,
            CanonicalUrl = $"https://src.example.com/{Guid.NewGuid():N}.json",
            Format = SourceFormat.AltStore,
            Status = status,
            TrustState = trust,
            RightsState = rights,
            ActivityTier = ActivityTier.Normal,
            CreatedAt = DateTimeOffset.UtcNow,
        }, CancellationToken.None);
        if (score is not null)
        {
            await using var c = await db.Db.OpenAsync(CancellationToken.None);
            await c.ExecuteAsync("UPDATE Sources SET QualityScore = @score, QualitySamples = 10 WHERE Id = @id", new { score, id });
        }

        return id;
    }

    public async Task<ObservationResult> ObserveAsync(long sourceId, params NormalizedListing[] listings)
    {
        var source = await _sources.GetAsync(sourceId, CancellationToken.None) ?? throw new InvalidOperationException("no source");
        return await _writer.ApplyObservationAsync(source, listings, DateTimeOffset.UtcNow, CancellationToken.None);
    }

    public static NormalizedListing Listing(string bundle, string name, AppCategory category = AppCategory.Games, string variantKey = "default",
        ModificationType modification = ModificationType.Unknown, IReadOnlyList<string>? tags = null, string? description = null,
        params NormalizedVersion[] versions) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = variantKey,
        VariantLabel = name,
        Modification = modification,
        Category = category,
        Developer = "Dev " + name,
        DeveloperKey = "dev-" + bundle,
        Description = description ?? "Description of " + name,
        IconUrl = $"https://img.example.com/{bundle}.png",
        Tags = tags ?? [],
        Versions = versions.Length > 0 ? versions : [Version(bundle, "1.0")],
    };

    public static NormalizedVersion Version(string bundle, string version, DateTimeOffset? released = null, string? minOs = null, string? host = null)
    {
        var url = $"https://{host ?? "dl.example.com"}/{bundle}/{version}.ipa";
        return new NormalizedVersion(version, "", released, url, UrlCanonicalizer.Hash(url), 1000, minOs, null, null, "meta-" + version);
    }

    public async Task<long> AppIdAsync(string bundle)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = @bundle ORDER BY Id LIMIT 1", new { bundle });
    }

    public static async Task<T> GetAsync<T>(HttpClient client, string url)
    {
        var resp = await client.GetAsync(url);
        var body = await resp.Content.ReadAsStringAsync();
        Assert.True(resp.IsSuccessStatusCode, $"GET {url} -> {(int)resp.StatusCode}: {body}");
        return JsonSerializer.Deserialize<T>(body, Json)!;
    }

    public static Task<HttpResponseMessage> PostAsync(HttpClient client, string url, object body) => client.PostAsJsonAsync(url, body, Json);
}
