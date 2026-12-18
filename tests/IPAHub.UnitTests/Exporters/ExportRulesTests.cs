using System.Text.Json;
using IPAHub.Application.Normalization;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Sources;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Exporters;

/// <summary>Display names, streaming output, the custom source allowlist and the per-listing version cap.</summary>
public sealed class ExportRulesTests
{
    private static readonly DateTimeOffset Day = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    private static ExportApp App(string name, string variantKey, string? label, IReadOnlyList<ExportVersion>? versions = null, long id = 1,
        IReadOnlyList<long>? sources = null) => new()
    {
        ApplicationId = id,
        VariantId = id * 10,
        Name = name,
        BundleId = "com.example." + id,
        VariantKey = variantKey,
        VariantLabel = label,
        IconUrl = "https://cdn.example.com/" + id + ".png",
        SourceIds = sources ?? [1],
        UpdatedAt = Day,
        Versions = versions ?? [V(id * 100, "1.0", Day, 1)],
    };

    private static ExportVersion V(long id, string version, DateTimeOffset? date, long source, DateTimeOffset? firstSeen = null) =>
        new(id, version, null, date, $"https://dl{source}.example.com/{id}.ipa", 1000, null, null, null, source, firstSeen);

    // ------------------------------------------------------------------ display name

    [Theory]
    [InlineData("Delta", "delta", "Delta", "Delta")] // the plain variant ingestion produces: label = name
    [InlineData("Delta", "delta:beta", "Delta – beta", "Delta (beta)")] // name and hint: only the hint is added
    [InlineData("Delta", "delta:beta", "delta - Beta", "Delta (Beta)")]
    [InlineData("Delta", "delta:beta", "Delta (Beta)", "Delta (Beta)")]
    [InlineData("Delta", "delta:pro", "Delta – Pro (Beta)", "Delta (Pro (Beta))")]
    [InlineData("YouTube", "modified:youtube", "YouTube", "YouTube")] // a modified variant without a hint
    [InlineData("YouTube", "uyou", "uYou+", "YouTube (uYou+)")] // a label that is not the name is kept whole
    [InlineData("Delta", "deltaforce", "Deltaforce", "Delta (Deltaforce)")] // the name must end at a word boundary
    [InlineData("Delta", "default", "Anything", "Delta")]
    [InlineData("Delta", "delta", null, "Delta")]
    [InlineData("Delta", "delta", "  ", "Delta")]
    [InlineData("Delta", "delta", "Delta –", "Delta")]
    [InlineData("Delta", "delta", "Delta ()", "Delta")]
    [InlineData("YouTube", "modified:youtube", "youtube", "YouTube")] // case alone adds nothing
    [InlineData("YouTube", "modified:youtube", "  YouTube  ", "YouTube")]
    // Symbols are part of a mod's name: it must never be shown as the stock app.
    [InlineData("YouTube", "modified:youtube", "YouTube++", "YouTube (YouTube++)")]
    [InlineData("Spotify", "modified:spotify", "Spotify+", "Spotify (Spotify+)")]
    [InlineData("YouTube", "modified:youtube", "YouTube - ++", "YouTube (YouTube - ++)")] // a symbol-only hint keeps the label whole
    [InlineData("YouTube", "modified:youtube", "YouTube++ – beta", "YouTube (YouTube++ – beta)")]
    [InlineData("Delta", "delta:mod", "Delta's Mod", "Delta (Delta's Mod)")] // the name must be followed by a separator
    [InlineData("Delta", "delta:beta", "Delta(Beta)", "Delta (Beta)")]
    public void Display_name_appends_only_the_part_of_the_label_that_differs_from_the_name(string name, string key, string? label, string expected) =>
        Assert.Equal(expected, ExportJson.DisplayName(App(name, key, label)));

    [Fact]
    public void Listings_labelled_by_ingestion_are_not_named_twice()
    {
        // Variant key and label exactly as the normalizer builds them for a plain and a hinted entry.
        var normalizer = new ListingNormalizer(new Classifier());
        var plain = normalizer.Normalize(Entry(null))!;
        var hinted = normalizer.Normalize(Entry("beta"))!;
        Assert.Equal("Delta", ExportJson.DisplayName(App(plain.Name, plain.VariantKey, plain.VariantLabel)));
        Assert.Equal("Delta (beta)", ExportJson.DisplayName(App(hinted.Name, hinted.VariantKey, hinted.VariantLabel)));

        static ParsedEntry Entry(string? hint) => new()
        {
            Name = "Delta",
            BundleId = "com.example.delta",
            VariantHint = hint,
            Versions = [new ParsedVersion("1.0", null, null, "https://dl.example.com/d.ipa", null, null, null, null)],
        };
    }

    [Fact]
    public void A_symbol_suffixed_mod_and_the_stock_app_get_different_names_in_every_format()
    {
        var stock = App("YouTube", "youtube", "YouTube", id: 1);
        var mod = App("YouTube", "modified:youtube", "YouTube++", id: 2);
        foreach (var exporter in new ICatalogExporter[] { new AltStoreFullExporter(), new ESignExporter(), new ScarletExporter(), new KSignExporter() })
        {
            using var ms = new MemoryStream();
            exporter.Write(ms, [stock, mod], ExportFixtures.Identity, new CatalogSnapshot(1, Day, [stock, mod], []));
            var json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
            Assert.Contains("\"name\":\"YouTube (YouTube++)\"", json, StringComparison.Ordinal);
            Assert.Contains("\"name\":\"YouTube\"", json, StringComparison.Ordinal);
        }
    }

    // ------------------------------------------------------------------ streaming

    private sealed class RecordingStream : Stream
    {
        public List<int> Writes { get; } = [];
        public long Total { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => Total;
        public override long Position { get => Total; set => throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            Writes.Add(buffer.Length);
            Total += buffer.Length;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    public static TheoryData<string> StreamingKeys => new() { "altstore", "sidestore", "ksign", "esign", "scarlet" };

    [Theory]
    [MemberData(nameof(StreamingKeys))]
    public void Exporters_hand_the_document_to_the_output_in_bounded_writes(string key)
    {
        ICatalogExporter exporter = key switch
        {
            "altstore" => new AltStoreExporter(),
            "sidestore" => new SideStoreExporter(),
            "ksign" => new KSignExporter(),
            "esign" => new ESignExporter(),
            _ => new ScarletExporter(),
        };
        var description = new string('d', 2000);
        var apps = Enumerable.Range(1, 3000)
            .Select(i => App("App " + i, "app" + i, null, id: i) with { Description = description, Category = AppCategory.Games })
            .ToList();
        var snapshot = new CatalogSnapshot(1, Day, apps, []);
        var output = new RecordingStream();
        exporter.Write(output, apps, ExportFixtures.Identity, snapshot);

        Assert.True(output.Total > 6_000_000, $"{output.Total} bytes");
        Assert.True(output.Writes.Count > 50, $"{output.Writes.Count} writes");
        // At most the threshold plus one listing is ever buffered.
        Assert.True(output.Writes.Max() < ExportJson.FlushThreshold + 16 * 1024, $"largest write {output.Writes.Max()} bytes");

        using var ms = new MemoryStream();
        exporter.Write(ms, apps, ExportFixtures.Identity, snapshot);
        using var doc = JsonDocument.Parse(ms.ToArray());
        Assert.Equal(ms.Length, output.Total);
    }

    // ------------------------------------------------------------------ sources allowlist

    [Fact]
    public void Source_allowlist_keeps_only_versions_linked_from_the_allowed_sources()
    {
        var mixed = App("Mixed", "mixed", null, [V(3, "3.0", Day.AddDays(3), 2), V(2, "2.0", Day.AddDays(2), 1), V(1, "1.0", Day.AddDays(1), 2)], id: 1, [1, 2]);
        var onlyOne = App("Only One", "only", null, [V(20, "1.0", Day, 1)], id: 2, [1, 2]); // listed by 2, but its link is source 1's
        var snapshot = new CatalogSnapshot(1, Day.AddDays(10), [mixed, onlyOne], []);

        var fromTwo = new ExportFilter { Key = "c", SourceIds = new HashSet<long> { 2 } }.Apply(snapshot);
        var kept = Assert.Single(fromTwo);
        Assert.Equal("Mixed", kept.Name);
        Assert.Equal(["3.0", "1.0"], kept.Versions.Select(v => v.Version));
        Assert.All(kept.Versions, v => Assert.Equal(2, v.SourceId));
        Assert.Equal([2L], kept.SourceIds);

        // The newest remaining version is the latest, and recency is judged on it.
        var fromOne = new ExportFilter { Key = "c", SourceIds = new HashSet<long> { 1 } }.Apply(snapshot);
        Assert.Equal("2.0", fromOne.Single(a => a.Name == "Mixed").Latest.Version);
        var recentFromOne = new ExportFilter { Key = "c", SourceIds = new HashSet<long> { 1 }, UpdatedWithinDays = 8 }.Apply(snapshot);
        Assert.Equal(["Mixed"], recentFromOne.Select(a => a.Name)); // 2.0 is 8 days old; Only One's 1.0 is 10

        // Every download URL written comes from an allowed source.
        using var ms = new MemoryStream();
        new AltStoreExporter().Write(ms, fromTwo, ExportFixtures.Identity, snapshot);
        Assert.DoesNotContain("dl1.example.com", System.Text.Encoding.UTF8.GetString(ms.ToArray()), StringComparison.Ordinal);

        // Without an allowlist nothing is restricted.
        Assert.Equal(3, new ExportFilter { Key = "all" }.Apply(snapshot).Single(a => a.Name == "Mixed").Versions.Count);
    }

    [Fact]
    public void Source_allowlist_judges_recency_on_the_remaining_builds_not_on_the_listing_update_time()
    {
        var now = Day.AddDays(30);
        // Source 1 has a build from yesterday; source 2 only an old build without a release date, first seen 20 days ago.
        // The listing as a whole was updated yesterday, by source 1.
        var shared = App("Shared", "shared", null, [V(2, "2.0", now.AddDays(-1), 1), V(1, "1.0", null, 2, firstSeen: now.AddDays(-20))], id: 1, [1, 2])
            with { UpdatedAt = now.AddDays(-1) };
        // Source 2's own listing: a build from 5 days ago.
        var fresh = App("Fresh", "fresh", null, [V(10, "1.0", now.AddDays(-5), 2)], id: 2, [2]) with { UpdatedAt = now.AddDays(-5) };
        // Source 2's build with no known date at all (a snapshot without first-seen dates), on a listing updated today.
        var undated = App("Undated", "undated", null, [V(20, "1.0", null, 1), V(21, "0.9", null, 2)], id: 3, [1, 2]) with { UpdatedAt = now };
        // Wholly source 2's and undated: nothing was removed, so its own update time (two days ago) still counts.
        var ownUndated = App("Own Undated", "own", null, [V(30, "1.0", null, 2)], id: 4, [2]) with { UpdatedAt = now.AddDays(-2) };
        var snapshot = new CatalogSnapshot(1, now, [shared, fresh, undated, ownUndated], []);

        var recent = new ExportFilter { Key = "c", SourceIds = new HashSet<long> { 2 }, UpdatedWithinDays = 7 }.Apply(snapshot);
        // Shared's remaining build is 20 days old; Undated's remaining build has no known date.
        Assert.Equal(["Fresh", "Own Undated"], recent.Select(a => a.Name));

        var top = new ExportFilter { Key = "c", SourceIds = new HashSet<long> { 2 }, Limit = 3 }.Apply(snapshot);
        Assert.Equal(["Fresh", "Own Undated", "Shared"], top.Select(a => a.Name)); // unknown recency ranks last

        Assert.Equal(now.AddDays(-20), ExportFilter.Recency(shared with { Versions = [shared.Versions[1]] }, versionsRemoved: true));
        Assert.Null(ExportFilter.Recency(undated with { Versions = [undated.Versions[1]] }, versionsRemoved: true));
        Assert.Equal(now, ExportFilter.Recency(undated, versionsRemoved: false));
    }

    [Fact]
    public void Recency_uses_the_first_seen_date_of_an_undated_latest_build_and_falls_back_to_the_update_time_only_when_unknown()
    {
        var now = Day.AddDays(30);
        // Latest build has no release date and was first seen 20 days ago; the application was touched today.
        var seenEarlier = App("Seen", "seen", null, [V(1, "1.0", null, 1, firstSeen: now.AddDays(-20))], id: 1) with { UpdatedAt = now };
        // No known date at all: the listing-wide update time is the only evidence left.
        var unknown = App("Unknown", "unknown", null, [V(2, "1.0", null, 1)], id: 2) with { UpdatedAt = now.AddDays(-2) };
        var released = App("Released", "released", null, [V(3, "1.0", now.AddDays(-1), 1)], id: 3) with { UpdatedAt = now.AddDays(-40) };
        var snapshot = new CatalogSnapshot(1, now, [seenEarlier, unknown, released], []);

        var recent = new ExportFilter { Key = "recent", UpdatedWithinDays = 7 }.Apply(snapshot);
        Assert.Equal(["Released", "Unknown"], recent.Select(a => a.Name));

        var top = new ExportFilter { Key = "top", Limit = 2 }.Apply(snapshot);
        Assert.Equal(["Released", "Unknown"], top.Select(a => a.Name));
        Assert.Equal(now.AddDays(-20), ExportFilter.Recency(seenEarlier, versionsRemoved: false));
    }

    // ------------------------------------------------------------------ version cap

    [Fact]
    public void Version_cap_prefers_dated_versions_so_date_required_formats_keep_the_listing()
    {
        var app = App("Capped", "capped", null, [V(3, "3.0", null, 1), V(2, "2.0", Day.AddDays(2), 1), V(1, "1.0", null, 1, firstSeen: Day)]);
        var snapshot = new CatalogSnapshot(1, Day, [app], []);

        var mini = new ExportFilter { Key = "mini", MaxVersionsPerApp = 1 }.Apply(snapshot);
        Assert.Equal(["2.0"], mini.Single().Versions.Select(v => v.Version));
        var lite = new ExportFilter { Key = "lite", MaxVersionsPerApp = 3 }.Apply(snapshot);
        Assert.Equal(["3.0", "2.0", "1.0"], lite.Single().Versions.Select(v => v.Version)); // undated ones fill the slots left, in order
        var two = new ExportFilter { Key = "two", MaxVersionsPerApp = 2 }.Apply(snapshot);
        Assert.Equal(["2.0", "1.0"], two.Single().Versions.Select(v => v.Version));

        using var ms = new MemoryStream();
        Assert.Equal(1, new AltStoreExporter().WriteCounted(ms, mini, ExportFixtures.Identity, snapshot));
    }

    // ------------------------------------------------------------------ stored snapshot

    [Fact]
    public async Task First_seen_date_survives_the_stored_snapshot_and_older_snapshots_read_as_unknown()
    {
        var snapshot = new CatalogSnapshot(1, Day, [App("Seen", "seen", null, [V(1, "1.0", null, 1, firstSeen: Day.AddHours(5))])], []);
        using var ms = new MemoryStream();
        IPAHub.Application.Publication.Custom.PublishedCatalogSnapshot.Write(ms, snapshot);
        var json = System.Text.Encoding.UTF8.GetString(ms.ToArray());
        Assert.DoesNotContain(nameof(ExportVersion.KnownDate), json, StringComparison.Ordinal); // derived, not stored

        ms.Position = 0;
        var read = await IPAHub.Application.Publication.Custom.PublishedCatalogSnapshot.ReadAsync(ms, CancellationToken.None);
        Assert.Equal(Day.AddHours(5), read.Apps[0].Versions[0].FirstSeenAt);
        Assert.Equal(Day.AddHours(5), read.Apps[0].Versions[0].KnownDate);

        // A snapshot stored before the field existed.
        var old = json.Replace(",\"FirstSeenAt\":\"2026-11-01T05:00:00+00:00\"", "", StringComparison.Ordinal);
        Assert.NotEqual(json, old);
        using var oldStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(old));
        var legacy = await IPAHub.Application.Publication.Custom.PublishedCatalogSnapshot.ReadAsync(oldStream, CancellationToken.None);
        Assert.Null(legacy.Apps[0].Versions[0].FirstSeenAt);
    }
}
