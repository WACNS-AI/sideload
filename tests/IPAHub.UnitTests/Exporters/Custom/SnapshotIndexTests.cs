using System.Text;
using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Exporters.Custom;

/// <summary>
/// Review finding: above the hold threshold every cache miss re-parsed the whole stored catalog (one full parse per
/// distinct filter). The index answers a filter from a few fields per listing and reads only the listings it keeps.
/// </summary>
public sealed class SnapshotIndexTests
{
    private static readonly string[] Queries =
    [
        "", "limit=1", "limit=2", "limit=3", "categories=games,emulators", "categories=apps&limit=1", "verified=true", "minScore=70",
        "minScore=0", "sources=2", "sources=1,2&limit=2", "updatedWithin=30", "updatedWithin=1", "categories=utilities&minScore=1",
        "verified=true&sources=2", "sort=name", "sort=name&limit=3", "sort=score&limit=4", "sort=score&sources=2",
    ];

    /// <summary>The fixture catalog plus listings that tie on date (ranked by application id, then variant id) and one
    /// with non-ASCII text, so byte offsets differ from character offsets.</summary>
    private static CatalogSnapshot Catalog()
    {
        var tie = new DateTimeOffset(2026, 11, 15, 0, 0, 0, TimeSpan.Zero);
        ExportApp Tied(long app, long variant, string name) => new()
        {
            ApplicationId = app,
            VariantId = variant,
            Name = name,
            BundleId = "com.tie." + app + "." + variant,
            Description = "Ünïcödé — 日本語 \n line",
            Category = AppCategory.Games,
            QualityScore = 80,
            SourceIds = [2, 3],
            UpdatedAt = tie,
            Versions = [new ExportVersion(app * 100 + variant, "1.0", null, tie, "https://dl.example.com/t.ipa", null, null, null, null, 2)],
        };

        return ExportFixtures.Snapshot([.. ExportFixtures.Apps, Tied(9, 2, "Tie B"), Tied(9, 1, "Tie A"), Tied(8, 5, "Tie C")]);
    }

    private static CustomRepoQuery Q(string query) =>
        CustomRepoQueryParser.Parse("altstore", Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query)).Query!;

    private static byte[] Bytes(CatalogSnapshot snapshot)
    {
        using var ms = new MemoryStream();
        PublishedCatalogSnapshot.Write(ms, snapshot);
        return ms.ToArray();
    }

    private static async Task<IReadOnlyList<ExportApp>> SelectAsync(SnapshotIndex index, byte[] file, ExportFilter filter, bool seekable)
    {
        var hits = index.Select(filter);
        Stream stream = seekable ? new MemoryStream(file) : new ForwardOnly(file);
        await using (stream)
        {
            var apps = await PublishedCatalogSnapshot.ReadAtAsync(stream, hits.Select(h => (h.Offset, h.Length)).ToList(), CancellationToken.None);
            return filter.Apply(index.Header with { Apps = apps });
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)] // a compressed snapshot cannot seek: it is read forward, skipping unparsed bytes
    public async Task Selecting_on_the_index_gives_exactly_what_filtering_the_whole_catalog_gives(bool seekable)
    {
        var catalog = Catalog();
        var file = Bytes(catalog);
        var index = await SnapshotIndex.BuildAsync(new MemoryStream(file), CancellationToken.None);
        Assert.Equal(catalog.Apps.Count, index.Count);
        Assert.Equal(catalog.CatalogRevision, index.Header.CatalogRevision);
        Assert.Equal(catalog.GeneratedAt, index.Header.GeneratedAt);
        Assert.Empty(index.Header.Apps);

        foreach (var q in Queries)
        {
            var filter = Q(q).ToFilter() with { MaxVersionsPerApp = 1 };
            var expected = filter.Apply(catalog);
            var actual = await SelectAsync(index, file, filter, seekable);
            Assert.Equal(expected.Select(a => a.ListingId), actual.Select(a => a.ListingId));
            Assert.Equal(expected.Select(a => a.Versions.Count), actual.Select(a => a.Versions.Count));
            Assert.True(index.Select(filter).Count <= filter.Limit, q); // never more listings read than the output holds
        }

        // A filter without a limit selects every listing that passes it.
        var unlimited = new ExportFilter { Key = "all", Modifications = new HashSet<ModificationType> { ModificationType.Modified } };
        Assert.Equal(unlimited.Apply(catalog).Select(a => a.ListingId), (await SelectAsync(index, file, unlimited, seekable)).Select(a => a.ListingId));
    }

    [Fact]
    public async Task The_scan_reports_where_each_listing_line_is()
    {
        var catalog = Catalog();
        var file = Bytes(catalog);
        var located = new List<(long Offset, int Length, ExportApp App)>();
        var header = await PublishedCatalogSnapshot.ScanAsync(new SmallReads(file), (o, l, a) => located.Add((o, l, a)), CancellationToken.None);

        Assert.Equal(catalog.CatalogRevision, header.CatalogRevision);
        Assert.Equal(catalog.Apps.Select(a => a.ListingId), located.Select(x => x.App.ListingId));
        foreach (var (offset, length, app) in located)
        {
            using var line = JsonDocument.Parse(file.AsMemory((int)offset, length));
            var e = line.RootElement.GetProperty("App");
            Assert.Equal(app.ListingId, $"{e.GetProperty("ApplicationId").GetInt64()}-{e.GetProperty("VariantId").GetInt64()}");
        }
    }

    [Fact]
    public async Task Blank_lines_carriage_returns_and_a_missing_final_newline_are_tolerated()
    {
        var text = Encoding.UTF8.GetString(Bytes(Catalog())).TrimEnd('\n').Replace("\n", "\r\n\r\n");
        var file = Encoding.UTF8.GetBytes(text);
        var index = await SnapshotIndex.BuildAsync(new MemoryStream(file), CancellationToken.None);
        var filter = Q("").ToFilter();
        Assert.Equal(filter.Apply(Catalog()).Select(a => a.ListingId), (await SelectAsync(index, file, filter, seekable: true)).Select(a => a.ListingId));
    }

    [Fact]
    public async Task A_damaged_snapshot_is_rejected_by_the_scan()
    {
        var lines = Encoding.UTF8.GetString(Bytes(Catalog())).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Task Scan(string text) => SnapshotIndex.BuildAsync(new MemoryStream(Encoding.UTF8.GetBytes(text)), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidDataException>(() => Scan(string.Join('\n', lines[..^1]))); // truncated
        await Assert.ThrowsAsync<InvalidDataException>(() => Scan(string.Join('\n', lines.Append(lines[1])))); // extra
        await Assert.ThrowsAsync<InvalidDataException>(() => Scan(string.Join('\n', lines.Prepend(lines[0])))); // two headers
        await Assert.ThrowsAsync<InvalidDataException>(() => Scan(""));
        await Assert.ThrowsAnyAsync<JsonException>(() => Scan(lines[0] + "\n{\"App\":"));
        await Assert.ThrowsAsync<InvalidDataException>(() => Scan("{\"Format\":\"ipahub-catalog-snapshot/1\",\"Snapshot\":null}"));
    }

    [Fact]
    public async Task A_line_read_past_the_end_of_a_shorter_file_is_damage_not_an_io_error()
    {
        var file = Bytes(Catalog());
        var index = await SnapshotIndex.BuildAsync(new MemoryStream(file), CancellationToken.None);
        var hits = index.Select(Q("").ToFilter()).Select(h => (h.Offset, h.Length)).ToList();
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PublishedCatalogSnapshot.ReadAtAsync(new MemoryStream(file[..(file.Length / 2)]), hits, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            PublishedCatalogSnapshot.ReadAtAsync(new ForwardOnly(file[..(file.Length / 2)]), hits, CancellationToken.None));
    }

    /// <summary>A stream that cannot seek, like a decompressing one.</summary>
    private sealed class ForwardOnly(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Seek(long offset, SeekOrigin loc) => throw new NotSupportedException();
        public override long Position { get => base.Position; set => throw new NotSupportedException(); }
    }

    /// <summary>Returns at most a few bytes per read, so lines cross buffer boundaries.</summary>
    private sealed class SmallReads(byte[] bytes) : MemoryStream(bytes)
    {
        public override int Read(byte[] buffer, int offset, int count) => base.Read(buffer, offset, Math.Min(count, 7));
        public override int Read(Span<byte> buffer) => base.Read(buffer[..Math.Min(buffer.Length, 7)]);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) => base.ReadAsync(buffer[..Math.Min(buffer.Length, 7)], ct);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => base.ReadAsync(buffer, offset, Math.Min(count, 7), ct);
    }
}
