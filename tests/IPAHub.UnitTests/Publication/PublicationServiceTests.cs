using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Domain;
using IPAHub.UnitTests.Exporters;

namespace IPAHub.UnitTests.Publication;

/// <summary>
/// Publication and rollback (spec §11): a rollback pins the restored generation so the scheduler's next publish does not
/// undo it; a takedown recorded after a generation was built makes it ineligible for rollback and releases its pin;
/// failures after the switch are not reported as failed publications; a generation missing on disk is rebuilt; every
/// file is validated before the switch; each edition names its own identifier and URL.
/// </summary>
public sealed class PublicationServiceTests
{
    private static JsonElement Read(PublicationHarness h, string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(h.Store.ResolveCurrent(path)!));
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task Each_edition_declares_its_own_identifier_and_source_url()
    {
        using var h = new PublicationHarness();
        await h.PublishChangeAsync();

        var expected = new Dictionary<string, string>
        {
            ["repo.json"] = "com.wacns.sideload",
            ["repo.full.json"] = "com.wacns.sideload.full",
            ["repo.games.json"] = "com.wacns.sideload.games",
            ["repo.sidestore.json"] = "com.wacns.sideload.sidestore",
            ["repo.esign.json"] = "com.wacns.sideload.esign",
        };
        foreach (var (path, identifier) in expected)
        {
            var root = Read(h, path);
            Assert.Equal(identifier, root.GetProperty("identifier").GetString());
            Assert.Equal("https://sideload.example.com/" + path, root.GetProperty("sourceURL").GetString());
        }

        Assert.Equal(expected.Count, expected.Values.Distinct().Count());
    }

    [Fact]
    public async Task Manifest_names_the_adapter_version_of_every_file()
    {
        using var h = new PublicationHarness();
        await h.PublishChangeAsync();

        var exporters = new ICatalogExporter[] { new AltStoreExporter(), new AltStoreFullExporter(), new SideStoreExporter(), new ESignExporter(), new ScarletExporter() }
            .ToDictionary(e => e.Key);
        var files = Read(h, "manifest.json").GetProperty("files").EnumerateArray().ToList();
        Assert.NotEmpty(files);
        foreach (var f in files)
        {
            var format = f.GetProperty("format").GetString()!;
            var expected = format == "sources" ? PublicationService.SourcesAdapterVersion : exporters[format].AdapterVersion;
            Assert.Equal(expected, f.GetProperty("adapterVersion").GetString());
        }

        Assert.Contains(files, f => f.GetProperty("path").GetString() == "repo.json" && f.GetProperty("adapterVersion").GetString() == "altstore-export/1");
        Assert.Contains(files, f => f.GetProperty("path").GetString() == "repo.full.json" && f.GetProperty("adapterVersion").GetString() == "altstore-full-export/1");
    }

    [Fact]
    public void Edition_identifiers_are_derived_from_the_file_name()
    {
        Assert.Equal("com.wacns.sideload", new EditionDefinition("repo.json", "altstore", new ExportFilter { Key = "all" }).Identifier("com.wacns.sideload"));
        Assert.Equal("com.wacns.sideload.lite", new EditionDefinition("repo.lite.json", "altstore", new ExportFilter { Key = "lite" }).Identifier("com.wacns.sideload"));
        Assert.Equal("com.wacns.sideload.my-edition", new EditionDefinition("repo.My_Edition.json", "altstore", new ExportFilter { Key = "x" }).Identifier("com.wacns.sideload"));
        // Every default edition has a distinct identifier.
        var ids = new DefaultEditionCatalog().Editions.Select(e => e.Identifier("com.wacns.sideload")).ToList();
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void Options_default_to_the_Sideload_identity()
    {
        var o = new PublicationOptions();
        Assert.Equal("Sideload", o.RepositoryName);
        Assert.Equal("com.wacns.sideload", o.RepositoryIdentifier);
        Assert.Contains("WACNS", o.Description, StringComparison.Ordinal);
        Assert.Equal("http://localhost:8080", o.BaseUrl);
    }

    [Fact]
    public async Task A_publication_stores_the_catalog_snapshot_it_was_built_from()
    {
        using var h = new PublicationHarness();
        var outcome = await h.PublishChangeAsync();
        var path = h.Store.Resolve(outcome.Generation!, PublishedCatalogSnapshot.RelativePath);
        Assert.NotNull(path);
        await using var input = File.OpenRead(path);
        var stored = await PublishedCatalogSnapshot.ReadAsync(input, CancellationToken.None);
        Assert.Equal(outcome.Revision, stored.CatalogRevision);
        Assert.Equal(h.Catalog.Snapshot.Apps.Select(a => a.ListingId), stored.Apps.Select(a => a.ListingId));
        // Internal: not listed among the public files.
        Assert.DoesNotContain(h.Publications.Files[outcome.PublicationId!.Value], f => f.Path == PublishedCatalogSnapshot.RelativePath);
    }

    [Fact]
    public async Task A_rollback_pins_the_restored_generation_so_the_next_publish_does_not_undo_it()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        var second = await h.PublishChangeAsync();
        var revisionBefore = h.Catalog.Revision;

        var rolled = await h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None);

        Assert.True(rolled.Published);
        Assert.Equal(first.Generation, h.Store.CurrentGeneration());
        Assert.Equal(first.PublicationId, h.Control.Pin?.PublicationId);
        Assert.Equal("op", h.Control.Pin?.PinnedBy);
        Assert.Equal(revisionBefore, h.Catalog.Revision); // not marked dirty
        Assert.Equal(PublishGate.Held, await h.Service.CheckGateAsync(CancellationToken.None));

        // A later catalog change (what used to undo the rollback a minute later) is held while pinned, even when forced.
        await h.Catalog.MarkDirtyAsync(h.Clock.GetUtcNow(), CancellationToken.None);
        var held = await h.Service.PublishAsync(CancellationToken.None, force: true);
        Assert.False(held.Published);
        Assert.Null(held.Error);
        Assert.Equal(first.Generation, h.Store.CurrentGeneration());
        Assert.Equal(PublicationState.Current, h.Publications.Row(first.PublicationId.Value).State);
        Assert.Equal(PublicationState.Superseded, h.Publications.Row(second.PublicationId!.Value).State);
    }

    [Fact]
    public async Task Unpinning_lets_the_next_publication_replace_the_pinned_generation()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        await h.PublishChangeAsync();
        await h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None);
        var revision = h.Catalog.Revision;

        var pin = await h.Service.UnpinAsync(CancellationToken.None);

        Assert.Equal(first.PublicationId, pin?.PublicationId);
        Assert.Null(h.Control.Pin);
        Assert.True(h.Catalog.Revision > revision); // marked dirty so the live catalog is published again
        Assert.Null(await h.Service.UnpinAsync(CancellationToken.None));
        Assert.Equal(PublishGate.Open, await h.Service.CheckGateAsync(CancellationToken.None));
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var next = await h.Service.PublishAsync(CancellationToken.None);
        Assert.True(next.Published, next.Error);
        Assert.Equal(next.Generation, h.Store.CurrentGeneration());
    }

    [Fact]
    public async Task A_rollback_past_a_takedown_is_refused_and_changes_nothing()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        var second = await h.PublishChangeAsync();
        h.Control.Revoked = p => p.Id == first.PublicationId ? "a takedown of variant 40 was recorded after the generation was built." : null;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None));

        Assert.Contains("takedown", ex.Message, StringComparison.Ordinal);
        Assert.Equal(second.Generation, h.Store.CurrentGeneration());
        Assert.Equal(PublicationState.Current, h.Publications.Row(second.PublicationId!.Value).State);
        Assert.Null(h.Control.Pin);
    }

    [Fact]
    public async Task A_takedown_after_the_pinned_generation_releases_the_pin_and_republishes()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        await h.PublishChangeAsync();
        await h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None);

        // A moderator takes a listing down after the rollback: the pinned generation still holds it.
        h.Catalog.Snapshot = h.Catalog.Snapshot with { Apps = h.Catalog.Snapshot.Apps.Where(a => a.VariantId != 40).ToList() };
        h.Control.Revoked = p => p.Id == first.PublicationId ? "a takedown of variant 40 was recorded after the generation was built." : null;
        var revision = h.Catalog.Revision;

        Assert.Equal(PublishGate.PublishNow, await h.Service.CheckGateAsync(CancellationToken.None));
        Assert.Null(h.Control.Pin);
        Assert.True(h.Catalog.Revision > revision); // dirty, so the queued publication rebuilds
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var next = await h.Service.PublishAsync(CancellationToken.None);
        Assert.True(next.Published, next.Error);
        Assert.DoesNotContain(Read(h, "repo.full.json").GetProperty("apps").EnumerateArray(),
            a => a.GetProperty("bundleIdentifier").GetString() == "com.example.pixelquest");
    }

    [Fact]
    public async Task The_publisher_itself_releases_a_pin_a_takedown_overrides()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        await h.PublishChangeAsync();
        await h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None);
        h.Control.Revoked = p => p.Id == first.PublicationId ? "a takedown was recorded later." : null;

        // The moderation path queues a publication at once (no scheduler tick in between).
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var next = await h.Service.PublishAsync(CancellationToken.None);

        Assert.True(next.Published, next.Error);
        Assert.Null(h.Control.Pin);
        Assert.Equal(next.Generation, h.Store.CurrentGeneration());
    }

    [Fact]
    public async Task A_fresh_install_publishes_once_even_with_a_clean_empty_catalog()
    {
        using var h = new PublicationHarness();
        // Nothing published yet: the gate asks for the first publication although the catalog never turned dirty.
        Assert.Equal(PublishGate.PublishNow, await h.Service.CheckGateAsync(CancellationToken.None));
        var first = await h.Service.PublishAsync(CancellationToken.None);
        Assert.True(first.Published, first.Error);
        Assert.NotNull(h.Store.ResolveCurrent("repo.json"));
        // Afterwards the normal dirty-catalog rule applies.
        Assert.Equal(PublishGate.Open, await h.Service.CheckGateAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_pin_on_a_publication_that_is_no_longer_current_is_dropped_without_a_rebuild()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        await h.PublishChangeAsync();
        h.Control.Pin = new PublicationPin(first.PublicationId!.Value, h.Clock.GetUtcNow(), "op");
        var revision = h.Catalog.Revision;

        Assert.Equal(PublishGate.Open, await h.Service.CheckGateAsync(CancellationToken.None));
        Assert.Null(h.Control.Pin);
        Assert.Equal(revision, h.Catalog.Revision);
    }

    [Fact]
    public async Task Rollback_and_publication_are_serialized_by_the_lock()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        await h.PublishChangeAsync();
        var current = h.Store.CurrentGeneration();

        await using (await h.Control.TryLockAsync(TimeSpan.Zero, CancellationToken.None))
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None));
            Assert.Contains("being generated", ex.Message, StringComparison.Ordinal);
            await h.Catalog.MarkDirtyAsync(h.Clock.GetUtcNow(), CancellationToken.None);
            var busy = await h.Service.PublishAsync(CancellationToken.None);
            Assert.False(busy.Published);
            Assert.NotNull(busy.Error); // the job retries
            Assert.Equal(current, h.Store.CurrentGeneration());
        }

        Assert.True((await h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None)).Published);
    }

    [Fact]
    public async Task Without_publication_control_rollback_is_refused_rather_than_unpinned()
    {
        using var h = new PublicationHarness(withControl: false);
        var first = await h.PublishChangeAsync();
        await h.PublishChangeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Service.RollbackAsync(first.PublicationId!.Value, "op", CancellationToken.None));
        Assert.Null(await h.Service.GetPinAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_current_generation_missing_on_disk_is_regenerated()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        // The publications volume is lost (or a VM is restored from a database backup only): no pointer, no generation.
        var generationDir = Path.GetDirectoryName(h.Store.ResolveCurrent("repo.json")!)!;
        var publicationsDir = Path.GetDirectoryName(Path.GetDirectoryName(generationDir)!)!;
        Directory.Delete(generationDir, recursive: true);
        File.Delete(Path.Combine(publicationsDir, "current"));
        Assert.Null(h.Store.CurrentGeneration());

        Assert.Equal(PublishGate.PublishNow, await h.Service.CheckGateAsync(CancellationToken.None));
        h.Clock.Advance(TimeSpan.FromMinutes(1));
        var rebuilt = await h.Service.PublishAsync(CancellationToken.None); // not dirty, not forced
        Assert.True(rebuilt.Published, rebuilt.Error);
        Assert.NotEqual(first.Generation, rebuilt.Generation);
        Assert.Equal(rebuilt.Generation, h.Store.CurrentGeneration());
        Assert.False((await h.Service.PublishAsync(CancellationToken.None)).Published); // and then up to date again
    }

    [Fact]
    public async Task A_transient_failure_to_record_the_switch_is_retried_not_reported_as_a_failed_publication()
    {
        using var h = new PublicationHarness();
        await h.PublishChangeAsync();
        h.Publications.FailMarkCurrent = 1;

        var outcome = await h.PublishChangeAsync();

        Assert.Null(outcome.Error);
        Assert.Equal(outcome.Generation, h.Store.CurrentGeneration());
        Assert.Equal(PublicationState.Current, h.Publications.Row(outcome.PublicationId!.Value).State);
        Assert.Null(h.Catalog.DirtySince);
    }

    [Fact]
    public async Task When_the_switch_cannot_be_recorded_the_previous_generation_is_restored()
    {
        using var h = new PublicationHarness();
        var first = await h.PublishChangeAsync();
        h.Publications.FailMarkCurrent = 10;
        h.Clock.Advance(TimeSpan.FromMinutes(5));
        await h.Catalog.MarkDirtyAsync(h.Clock.GetUtcNow(), CancellationToken.None);

        var outcome = await h.Service.PublishAsync(CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.NotNull(outcome.Error);
        Assert.Equal(first.Generation, h.Store.CurrentGeneration()); // disk agrees with the DB
        Assert.Equal(PublicationState.Failed, h.Publications.Row(outcome.PublicationId!.Value).State);
        Assert.Equal(PublicationState.Current, h.Publications.Row(first.PublicationId!.Value).State);
        Assert.NotNull(h.Catalog.DirtySince); // retried later
    }

    [Fact]
    public async Task Cancellation_before_the_switch_records_the_publication_as_failed()
    {
        using var h = new PublicationHarness();
        await h.Catalog.MarkDirtyAsync(h.Clock.GetUtcNow(), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        h.Catalog.OnLoad = cts.Cancel; // the host shuts down while the generation is being built

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => h.Service.PublishAsync(cts.Token));

        Assert.Null(h.Store.CurrentGeneration());
        var row = (await h.Publications.ListAsync(1, CancellationToken.None)).Single();
        Assert.Equal(PublicationState.Failed, row.State); // not left Building forever
        Assert.Contains("Cancelled", row.Error, StringComparison.Ordinal);
        Assert.True((await h.Control.TryLockAsync(TimeSpan.Zero, CancellationToken.None)) is not null); // lock released
    }

    /// <summary>An exporter whose output does not match what it reports (a bug the validator must catch).</summary>
    private sealed class LyingExporter(string key, bool malformed) : ICountingCatalogExporter, IShapedCatalogExporter
    {
        public string Key => key;
        public string AdapterVersion => "lying/1";
        public ExportDocumentShape Shape => ExportDocumentShape.SourceWithApps;

        public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot) =>
            WriteCounted(output, apps, identity, snapshot);

        public int WriteCounted(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot, string? sourceUrl = null)
        {
            var body = malformed ? """{"name":"x","identifier":"y","sourceURL":"z","apps":[{}""" : """{"name":"x","identifier":"y","sourceURL":"z","apps":[]}""";
            output.Write(System.Text.Encoding.UTF8.GetBytes(body));
            return apps.Count; // claims every listing
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_export_that_fails_validation_is_never_activated(bool malformed)
    {
        using var h = new PublicationHarness([new LyingExporter("lying", malformed)],
            [.. PublicationHarness.DefaultEditions, new EditionDefinition("repo.lying.json", "lying", new ExportFilter { Key = "all" })]);
        await h.Catalog.MarkDirtyAsync(h.Clock.GetUtcNow(), CancellationToken.None);

        var outcome = await h.Service.PublishAsync(CancellationToken.None);

        Assert.False(outcome.Published);
        Assert.Contains("repo.lying.json", outcome.Error, StringComparison.Ordinal);
        Assert.Null(h.Store.CurrentGeneration());
        Assert.Empty(h.Store.ListGenerations()); // never sealed
        Assert.Equal(PublicationState.Failed, h.Publications.Row(outcome.PublicationId!.Value).State);
    }

    [Fact]
    public async Task Every_file_is_recorded_as_validated_before_the_switch()
    {
        using var h = new PublicationHarness();
        var outcome = await h.PublishChangeAsync();
        var files = h.Publications.Files[outcome.PublicationId!.Value];
        Assert.Contains(files, f => f.Path == "sources.json");
        Assert.Contains(files, f => f.Path == "repo.scarlet.json" && f.EntryCount == 5);
        Assert.Contains(files, f => f.Path == "repo.games.json" && f.EntryCount == 1);
    }
}
