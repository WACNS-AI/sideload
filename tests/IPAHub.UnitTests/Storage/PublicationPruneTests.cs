using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Storage;

/// <summary>
/// FilePublicationStore.Prune (review findings: disk use bounded only by generation count; a rollback target vanished
/// after 10 republishes; no Prune tests): count, the replaced generation, hourly rollback points, the total size bound,
/// and that the current and the pinned generation are never deleted.
/// </summary>
public sealed class PublicationPruneTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 12, 30, 0, TimeSpan.Zero);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "ipahub-prune-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeTimeProvider _clock = new(T0);
    private readonly FakePins _pins = new();

    private sealed class FakePins : IPinnedGenerationSource
    {
        public string? Pinned { get; set; }
        public bool Fail { get; set; }

        public string? PinnedGeneration() => Fail ? throw new InvalidOperationException("database unavailable") : Pinned;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private FilePublicationStore Store(long maxBytes = 0, int anchorHours = 0, IPinnedGenerationSource? pins = null) =>
        new(Options.Create(new StorageOptions { Root = _root, MaxPublicationBytes = maxBytes, RollbackAnchorHours = anchorHours }), _clock, pins ?? _pins);

    /// <summary>A generation name as PublicationService makes it, built <paramref name="minutesAfterT0"/> after T0.</summary>
    private static string Gen(int minutesAfterT0, string tag = "a") => $"{T0.AddMinutes(minutesAfterT0).UtcDateTime:yyyyMMdd'T'HHmmss}-r1-{tag}";

    private static void Seal(FilePublicationStore store, string generation, int bytes = 100, bool activate = true)
    {
        using (var staging = store.Begin(generation))
        {
            var body = new byte[bytes];
            new Random(42).NextBytes(body); // the same incompressible bytes everywhere: every generation has the same size
            staging.WriteFile("repo.json", s => s.Write(body));
            staging.Seal();
        }

        if (activate) store.Activate(generation);
    }

    [Fact]
    public void Keeps_the_newest_generations_the_current_and_the_replaced_one()
    {
        var store = Store();
        var gens = Enumerable.Range(0, 6).Select(i => Gen(i)).ToList();
        foreach (var g in gens) Seal(store, g);

        Assert.Equal(3, store.Prune(keep: 3));
        Assert.Equal([gens[5], gens[4], gens[3]], store.ListGenerations());
        Assert.Equal(gens[5], store.CurrentGeneration());

        // keep 0 still keeps one (the newest, here current) and the generation the current one replaced.
        Assert.Equal(1, store.Prune(keep: 0));
        Assert.Equal([gens[5], gens[4]], store.ListGenerations());
        Assert.Equal(0, store.Prune(keep: 1));
    }

    [Fact]
    public void The_generation_the_last_switch_replaced_is_kept_beyond_the_count()
    {
        var store = Store();
        var gens = Enumerable.Range(0, 5).Select(i => Gen(i)).ToList();
        foreach (var g in gens) Seal(store, g);
        store.Activate(gens[1]); // rollback to gens[1]
        store.Activate(gens[2]); // then to gens[2]: gens[1] was replaced

        Assert.Equal(2, store.Prune(keep: 1));

        Assert.Equal([gens[4], gens[2], gens[1]], store.ListGenerations()); // newest, current, replaced
        Assert.Equal(gens[2], store.CurrentGeneration());
    }

    [Fact]
    public void The_pinned_generation_is_never_pruned_and_nothing_is_when_the_pin_cannot_be_read()
    {
        var store = Store(maxBytes: 1); // even over the size bound
        var gens = Enumerable.Range(0, 5).Select(i => Gen(i)).ToList();
        foreach (var g in gens) Seal(store, g);
        _pins.Pinned = gens[1];

        _pins.Fail = true;
        Assert.Equal(0, store.Prune(keep: 1));
        Assert.Equal(5, store.ListGenerations().Count);

        _pins.Fail = false;
        store.Prune(keep: 1);
        Assert.Equal([gens[4], gens[1]], store.ListGenerations()); // current and pinned only: the bound cannot be met
    }

    [Fact]
    public void A_store_without_a_pin_source_or_database_still_prunes()
    {
        var store = new FilePublicationStore(Options.Create(new StorageOptions { Root = _root, RollbackAnchorHours = 0 }), _clock);
        foreach (var i in Enumerable.Range(0, 4)) Seal(store, Gen(i));
        Assert.Equal(2, store.Prune(keep: 2));
        Assert.Null(MySqlPinnedGenerationSource.TryCreate(null));
        Assert.Null(MySqlPinnedGenerationSource.TryCreate(new IPAHub.Infrastructure.Persistence.DatabaseOptions()));
    }

    [Fact]
    public void Generation_size_counts_every_file_and_its_compressed_siblings()
    {
        var store = Store();
        Seal(store, Gen(0), bytes: 5000);
        var dir = Path.GetDirectoryName(store.Resolve(Gen(0), "repo.json"))!;
        var expected = new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

        Assert.True(File.Exists(Path.Combine(dir, "repo.json.gz")) && File.Exists(Path.Combine(dir, "repo.json.br")));
        Assert.Equal(expected, store.GenerationBytes(Gen(0)));
        Assert.True(store.GenerationBytes(Gen(0)) > 5000);
        Assert.Equal(0, store.GenerationBytes("missing"));
    }

    [Fact]
    public void Over_the_size_bound_the_oldest_kept_generations_go_first_and_the_replaced_one_last()
    {
        var gens = Enumerable.Range(0, 6).Select(i => Gen(i)).ToList();
        var probe = Store();
        foreach (var g in gens) Seal(probe, g, bytes: 10_000);
        var each = probe.GenerationBytes(gens[0]);
        Assert.All(gens, g => Assert.Equal(each, probe.GenerationBytes(g)));

        // Room for three: the count would keep all six.
        var store = Store(maxBytes: 3 * each);
        Assert.Equal(3, store.Prune(keep: 10));
        Assert.Equal([gens[5], gens[4], gens[3]], store.ListGenerations());

        // Room for one and a half: the current stays, the replaced one goes after every older one.
        store = Store(maxBytes: each + each / 2);
        Assert.Equal(2, store.Prune(keep: 10));
        Assert.Equal([gens[5]], store.ListGenerations());
    }

    [Fact]
    public void Under_the_size_bound_the_replaced_generation_outlives_older_ones()
    {
        var gens = Enumerable.Range(0, 4).Select(i => Gen(i)).ToList();
        var store = Store();
        foreach (var g in gens) Seal(store, g, bytes: 10_000);
        var each = store.GenerationBytes(gens[0]);
        store.Activate(gens[1]); // rollback to gens[1]: gens[3] was replaced

        store = Store(maxBytes: 2 * each);
        store.Prune(keep: 10);

        Assert.Equal([gens[3], gens[1]], store.ListGenerations());
        Assert.Equal(gens[1], store.CurrentGeneration());
    }

    [Fact]
    public void The_first_generation_of_each_recent_hour_stays_as_a_rollback_point()
    {
        var store = Store(anchorHours: 3);
        // T0 is 12:30. Hours 09, 10, 11 and 12: two generations each.
        var gens = new List<string>();
        foreach (var hour in new[] { -3, -2, -1, 0 })
            foreach (var minute in new[] { -20, 10 })
            {
                var g = Gen(hour * 60 + minute, tag: "h" + (hour + 3) + "m" + (minute + 20));
                gens.Add(g);
                Seal(store, g);
            }

        _clock.Advance(TimeSpan.FromMinutes(45)); // 13:15: newest generation is 12:40, hours 11, 12 and 13 are recent
        store.Prune(keep: 1);

        var kept = store.ListGenerations();
        Assert.Contains(gens[7], kept); // newest, current
        Assert.Contains(gens[6], kept); // replaced by the current
        Assert.Contains(gens[4], kept); // first of 11:xx (11:10)
        Assert.DoesNotContain(gens[5], kept); // second of 11:xx
        Assert.DoesNotContain(gens[2], kept); // 10:xx is past the window
        Assert.DoesNotContain(gens[0], kept);
        Assert.Equal(3, kept.Count); // gens[6] (12:10) is both the replaced one and the first of 12:xx

        // The hour of a generation whose name carries no time comes from its directory.
        Seal(store, "0-manual", activate: false);
        Directory.SetLastWriteTimeUtc(Path.GetDirectoryName(store.Resolve("0-manual", "repo.json"))!, T0.AddHours(-10).UtcDateTime);
        Assert.Equal(T0.AddHours(-10).UtcDateTime, store.GenerationTime("0-manual"));
        store.Prune(keep: 1);
        Assert.False(store.Exists("0-manual"));
        Assert.Equal(3, store.ListGenerations().Count);
    }

    [Fact]
    public void Hourly_rollback_points_give_way_to_the_size_bound()
    {
        var probe = Store();
        var gens = Enumerable.Range(0, 4).Select(i => Gen(i * 60 - 200, tag: "x" + i)).ToList();
        foreach (var g in gens) Seal(probe, g, bytes: 10_000);
        var each = probe.GenerationBytes(gens[0]);

        var store = Store(maxBytes: 2 * each, anchorHours: 24);
        store.Prune(keep: 1);

        Assert.Equal([gens[3], gens[2]], store.ListGenerations());
    }

    [Fact]
    public void Abandoned_staging_directories_are_removed_after_an_hour()
    {
        if (!OperatingSystem.IsWindows()) return; // directory creation times can only be set reliably on Windows
        var store = Store();
        Seal(store, Gen(0));
        var staging = Path.Combine(_root, "publications", "staging");
        var old = Directory.CreateDirectory(Path.Combine(staging, "old")).FullName;
        File.WriteAllText(Path.Combine(old, "repo.json"), "{}");
        Directory.SetCreationTimeUtc(old, DateTime.UtcNow.AddHours(-2));
        var fresh = Directory.CreateDirectory(Path.Combine(staging, "fresh")).FullName;

        store.Prune(keep: 5);

        Assert.False(Directory.Exists(old));
        Assert.True(Directory.Exists(fresh));
        Assert.True(store.Exists(Gen(0)));
    }

    [Fact]
    public void Defaults_bound_publications_to_two_gibibytes_with_a_day_of_hourly_rollback_points()
    {
        var o = new StorageOptions();
        Assert.Equal(2L * 1024 * 1024 * 1024, o.MaxPublicationBytes);
        Assert.Equal(StorageOptions.DefaultMaxPublicationBytes, o.MaxPublicationBytes);
        Assert.Equal(24, o.RollbackAnchorHours);
    }
}
