using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Normalization;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Icons;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.UnitTests.Icons;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.Icons;

/// <summary>A project's app files, from its release list to the catalog (ADR 0017), with the real reader, writer and database.</summary>
public sealed class AppFileTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-files-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _repo = "o_" + Guid.NewGuid().ToString("N")[..10] + "/app";
    private readonly string _vendor = "org.v" + Guid.NewGuid().ToString("N")[..10];
    private readonly Web _web = new();

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { }
    }

    /// <summary>GitHub's API, its files and the App Store. An address that is not there answers 404.</summary>
    private sealed class Web : ISafeFetcher
    {
        public Dictionary<string, byte[]> Pages { get; } = [];
        public HashSet<string> Down { get; } = [];
        public List<string> Asked { get; } = [];

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            Asked.Add(request.Url);
            if (Down.Contains(request.Url)) return Task.FromResult(new FetchResponse { Status = FetchStatus.Failed, ErrorCode = "timeout" });
            if (!Pages.TryGetValue(request.Url, out var page))
            {
                if (!request.Url.StartsWith("https://itunes.apple.com/", StringComparison.Ordinal))
                    return Task.FromResult(new FetchResponse { Status = FetchStatus.Failed, ErrorCode = "http_404", Permanent = true });
                page = """{"resultCount":0,"results":[]}"""u8.ToArray();
            }

            var body = request.Range is { } r ? page[(int)r.From..(int)Math.Min(page.Length, r.From + r.Length)] : page;
            return Task.FromResult(new FetchResponse
            {
                Status = FetchStatus.Ok, HttpStatus = 200, Body = body, ContentHash = Convert.ToHexStringLower(SHA256.HashData(page)), TotalLength = page.Length,
            });
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
        public int Opened(string file) => Asked.Count(a => a.EndsWith("/" + file, StringComparison.Ordinal));
    }

    private sealed class Snapshots : ISnapshotStore
    {
        public Task<string> SaveAsync(long sourceId, string contentHash, ReadOnlyMemory<byte> body, CancellationToken ct) => Task.FromResult("k");
        public Task<byte[]?> LoadAsync(string storageKey, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    }

    private sealed class Settings(Db database) : ISourceSettingsReader
    {
        public async Task<string?> GetSettingsJsonAsync(long sourceId, CancellationToken ct)
        {
            await using var c = await database.OpenAsync(ct);
            return await c.ExecuteScalarAsync<string?>("SELECT SettingsJson FROM Sources WHERE Id = @sourceId", new { sourceId });
        }
    }

    private static byte[] Ipa(string bundle, string name, params string[] more) => IconFixtures.Ipa(
        [("Payload/A.app/Info.plist", IconFixtures.XmlInfo($"<key>CFBundleIdentifier</key><string>{bundle}</string><key>CFBundleDisplayName</key><string>{name}</string>"
            + "<key>CFBundleShortVersionString</key><string>1.0</string>")), .. more.Select(m => (m, new byte[] { 1 }))]);

    /// <summary>One release of the project; its files are served too. Null content: the address answers 404.</summary>
    private object Release(string tag, params (string Name, byte[]? Content)[] files)
    {
        foreach (var (name, content) in files)
            if (content is not null) _web.Pages[Url(tag, name)] = content;
        return new
        {
            tag_name = tag, draft = false, prerelease = false, published_at = "2026-12-01T00:00:00Z",
            assets = files.Select(f => new { name = f.Name, state = "uploaded", size = 1000 + f.Name.Length, browser_download_url = Url(tag, f.Name) }),
        };
    }

    private string Url(string tag, string name) => $"https://github.com/{_repo}/releases/download/{tag}/{name}";
    private string Api(string rest) => $"https://api.github.com/repos/{_repo}/releases{rest}";
    private void Serve(string rest, object document) => _web.Pages[Api(rest)] = JsonSerializer.SerializeToUtf8Bytes(document);

    private async Task<long> AddSource(string rest, string bundle, string name, string? pattern, string status = "Active")
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return await c.ExecuteScalarAsync<long>("""
            INSERT INTO Sources (Name, CanonicalUrl, UrlHash, Format, Status, TrustState, RightsState, Visibility, SettingsJson, CreatedAt, UpdatedAt)
            VALUES (@name, @url, @hash, 'GitHubReleases', @status, 'Unreviewed', 'Permitted', 'Listed', @settings, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
            SELECT LAST_INSERT_ID();
            """, new { name, url = Api(rest), hash = UrlCanonicalizer.Hash(Api(rest)), status, settings = JsonSerializer.Serialize(new { bundleId = bundle, name, assetPattern = pattern }) });
    }

    private async Task<IngestionResult> Fetch(long id)
    {
        var icons = new AppIconFiles(Options.Create(new StorageOptions { Root = _storage }));
        var publication = Options.Create(new PublicationOptions { BaseUrl = "https://sideload.example" });
        var service = new IngestionService(new SourceRepository(db.Db), _web, new Snapshots(), new CatalogWriter(db.Db),
            new AdapterRegistry([new GitHubReleasesAdapter()]), new ListingNormalizer(new Classifier()), Options.Create(new IngestionOptions()), TimeProvider.System,
            NullLogger<IngestionService>.Instance, new Settings(db.Db), new IngestionStateStore(db.Db), null, null,
            new AppFileReader(db.Db, _web, icons, publication, TimeProvider.System, NullLogger<AppFileReader>.Instance));
        return await service.RunAsync(id, null, CancellationToken.None);
    }

    /// <summary>What the source lists now: "app name version file".</summary>
    private async Task<string[]> Listed(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("""
            SELECT CONCAT(v.Label, ' ', ver.VersionRaw, ' ', SUBSTRING_INDEX(l.Url, '/', -1))
            FROM VersionSources vs JOIN Versions ver ON ver.Id = vs.VersionId JOIN Variants v ON v.Id = ver.VariantId
            JOIN DownloadLinks l ON l.VersionId = ver.Id AND l.SourceId = vs.SourceId AND l.RetiredAt IS NULL
            WHERE vs.SourceId = @id AND vs.AbsentSince IS NULL AND vs.Eligibility = 'Eligible' ORDER BY 1
            """, new { id })).ToArray();
    }

    private async Task<Dictionary<string, (string State, string? Reason)>> Records(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<(string, string, string, string?)>("SELECT ReleaseTag, FileName, State, Reason FROM SourceAppFiles WHERE SourceId = @id", new { id }))
            .ToDictionary(r => $"{r.Item1}/{r.Item2}", r => (r.Item3, r.Item4));
    }

    [MySqlFact]
    public async Task A_renamed_file_keeps_its_app_and_a_new_file_becomes_a_new_app()
    {
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App"))));
        await Fetch(id);
        Assert.Equal(["My App v1 App.ipa"], await Listed(id));

        Serve("/latest", Release("v2", ("Completely-Different.ipa", Ipa(_vendor + ".app", "App")), ("Ultra.ipa", Ipa(_vendor + ".ultra", "Ultra"))));
        Assert.Equal(FetchOutcome.Changed, (await Fetch(id)).Outcome);
        Assert.Equal(["My App v2 Completely-Different.ipa", "Ultra v2 Ultra.ipa"], await Listed(id));

        // Unchanged: nothing is opened again.
        var opened = _web.Asked.Count;
        await Fetch(id);
        Assert.Equal(opened + 1, _web.Asked.Count);
    }

    [MySqlFact]
    public async Task Editions_released_in_turn_all_stay_and_are_found_in_older_releases()
    {
        // As Marble Blast: the newest release holds another edition than the one the source was added for.
        var id = await AddSource("/latest", _vendor + ".platinum", "Platinum", "Platinum-iOS.ipa");
        var ultra = Release("1.4.3-mbu", ("Ultra-iOS.ipa", Ipa(_vendor + ".ultra", "Ultra")));
        var platinum = Release("1.7.4", ("Platinum-iOS.ipa", Ipa(_vendor + ".platinum", "Platinum")));
        var older = Release("1.7.3", ("Platinum-iOS.ipa", Ipa(_vendor + ".platinum", "Platinum")));
        Serve("/latest", ultra);
        Serve("?per_page=100", new[] { ultra, platinum, older });
        await Fetch(id);
        Assert.Equal(["Platinum 1.7.4 Platinum-iOS.ipa", "Ultra 1.4.3-mbu Ultra-iOS.ipa"], await Listed(id));

        var next = Release("1.7.5", ("Platinum-iOS.ipa", Ipa(_vendor + ".platinum", "Platinum")));
        Serve("/latest", next);
        Serve("?per_page=100", new[] { next, ultra, platinum, older });
        await Fetch(id);
        Assert.Equal(["Platinum 1.7.5 Platinum-iOS.ipa", "Ultra 1.4.3-mbu Ultra-iOS.ipa"], await Listed(id));

        // The longer list cannot be read: nothing is taken for removed, the fetch is tried again.
        Serve("/latest", Release("1.4.4-mbu", ("Ultra-iOS.ipa", Ipa(_vendor + ".ultra", "Ultra"))));
        _web.Down.Add(Api("?per_page=100"));
        Assert.Equal(FetchOutcome.TransientFailure, (await Fetch(id)).Outcome);
        Assert.Equal(["Platinum 1.7.5 Platinum-iOS.ipa", "Ultra 1.4.3-mbu Ultra-iOS.ipa"], await Listed(id));
    }

    [MySqlFact]
    public async Task Every_file_has_a_record_and_doubtful_ones_are_not_listed()
    {
        var other = await AdminTestData.SourceAsync(db.Db);
        var foreign = "com.v" + Guid.NewGuid().ToString("N")[..10] + ".app";
        var variant = await AdminTestData.VariantAsync(db.Db, await AdminTestData.AppAsync(db.Db, foreign), "x");
        await AdminTestData.ObservationAsync(db.Db, variant, other, "1");
        var store = "net.v" + Guid.NewGuid().ToString("N")[..10] + ".app";
        _web.Pages[$"https://itunes.apple.com/lookup?bundleId={store}"] = """{"resultCount":1,"results":[{"trackName":"Shop","sellerName":"Shop Ltd"}]}"""u8.ToArray();

        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1",
            ("App.ipa", Ipa(_vendor + ".app", "App")),
            ("App-debug.ipa", Ipa(_vendor + ".app", "App")),
            ("Tweak.ipa", Ipa(_vendor + ".tweak", "Tweak", "Payload/A.app/Frameworks/CydiaSubstrate.framework/CydiaSubstrate")),
            ("Tube.ipa", Ipa(_vendor + ".tube", "YouTube Plus")),
            ("Known.ipa", Ipa(foreign, "Known")),
            ("Shop.ipa", Ipa(store, "Shop")),
            ("Broken.ipa", new byte[500]),
            ("Fine.ipa", Ipa("dev.v" + Guid.NewGuid().ToString("N")[..10] + ".fine", "Fine"))));
        await Fetch(id);

        Assert.Equal(["Fine v1 Fine.ipa", "My App v1 App.ipa"], await Listed(id));
        var records = await Records(id);
        Assert.Equal(["v1/App-debug.ipa SameApp", "v1/App.ipa Listed", "v1/Broken.ipa Unreadable", "v1/Fine.ipa Listed", "v1/Known.ipa Quarantined", "v1/Shop.ipa Quarantined",
            "v1/Tube.ipa Quarantined", "v1/Tweak.ipa Quarantined"], records.Select(r => $"{r.Key} {r.Value.State}").Order(StringComparer.Ordinal));
        Assert.Contains("Shop Ltd", records["v1/Shop.ipa"].Reason);
        Assert.Contains($"Source {other}", records["v1/Known.ipa"].Reason);
    }

    [MySqlFact]
    public async Task An_app_is_listed_only_after_the_app_store_was_asked()
    {
        var bundle = "dev.v" + Guid.NewGuid().ToString("N")[..10] + ".late";
        var lookup = $"https://itunes.apple.com/lookup?bundleId={bundle}";
        _web.Down.Add(lookup);
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App")), ("Late.ipa", Ipa(bundle, "Late"))));
        await Fetch(id);
        Assert.Equal("Waiting", (await Records(id))["v1/Late.ipa"].State);
        Assert.Equal(["My App v1 App.ipa"], await Listed(id));

        // Asked again although the document did not change, without opening the files again.
        _web.Down.Clear();
        var opened = _web.Opened("Late.ipa");
        await Fetch(id);
        Assert.Equal(["Late v1 Late.ipa", "My App v1 App.ipa"], await Listed(id));
        Assert.Equal(opened, _web.Opened("Late.ipa"));
    }

    [MySqlFact]
    public async Task Sources_of_one_project_do_not_list_each_others_apps()
    {
        var full = await AddSource("/latest", _vendor + ".full", "Full", "Full.ipa");
        var lite = await AddSource("?per_page=99", _vendor + ".lite", "Lite", "Lite.ipa");
        var release = Release("v1", ("Full.ipa", Ipa(_vendor + ".full", "Full")), ("Lite.ipa", Ipa(_vendor + ".lite", "Lite")), ("Third.ipa", Ipa(_vendor + ".third", "Third")));
        Serve("/latest", release);
        Serve("?per_page=99", new[] { release });
        await Fetch(full);
        await Fetch(lite);
        Assert.Equal(["Full v1 Full.ipa", "Third v1 Third.ipa"], await Listed(full));
        Assert.Equal(["Lite v1 Lite.ipa"], await Listed(lite));
        Assert.Equal("OtherSource", (await Records(lite))["v1/Third.ipa"].State);
    }

    [MySqlFact]
    public async Task Files_beyond_the_limit_are_recorded_and_opened_at_the_next_fetches()
    {
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        var files = Enumerable.Range(0, AppFileReader.MaxOpened + 2).Select(i => ($"N{i:00}.ipa", (byte[]?)Ipa($"{_vendor}.n{i}", $"N{i:00}")));
        Serve("/latest", Release("v1", [("App.ipa", Ipa(_vendor + ".app", "App")), .. files]));
        await Fetch(id);
        Assert.Equal(AppFileReader.MaxOpened + 3, (await Records(id)).Count);
        Assert.Equal(AppFileReader.MaxOpened + 1, (await Listed(id)).Length); // and the own app, by its name
        await Fetch(id);
        Assert.Equal(AppFileReader.MaxOpened + 3, (await Listed(id)).Length);
    }

    [MySqlFact]
    public async Task An_administrator_approves_or_rejects_a_held_app()
    {
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App")), ("Tube.ipa", Ipa(_vendor + ".tube", "YouTube Plus"))));
        await Fetch(id);

        using var factory = new HostFactory(db);
        using var admin = AdminTestData.Client(factory, "op", "Operator");
        var held = Assert.Single((await admin.GetFromJsonAsync<Page<AppFileDto>>($"{AdminTestData.Base}/app-files?state=Quarantined&source={id}"))!.Items);
        Assert.Equal(("YouTube Plus", "Tube.ipa", false), (held.AppName, held.FileName, held.OwnApp));

        async Task<int> Decide(HttpClient client, long file, object body) => (int)(await client.PostAsJsonAsync($"{AdminTestData.Base}/app-files/{file}/decision", body)).StatusCode;
        using var auditor = AdminTestData.Client(factory, "au", "Auditor");
        Assert.Equal(403, await Decide(auditor, held.Id, new { approve = true, reason = "It is theirs" }));
        Assert.Equal(400, await Decide(admin, held.Id, new { reason = "It is theirs" }));
        Assert.Equal(404, await Decide(admin, 999_999_999, new { approve = true, reason = "It is theirs" }));
        var own = Assert.Single((await admin.GetFromJsonAsync<Page<AppFileDto>>($"{AdminTestData.Base}/app-files?state=Listed&source={id}"))!.Items);
        Assert.Equal(409, await Decide(admin, own.Id, new { approve = false, reason = "Not wanted" }));

        Assert.Equal(200, await Decide(admin, held.Id, new { approve = true, reason = "It is theirs" }));
        await Fetch(id);
        Assert.Equal(["My App v1 App.ipa", "YouTube Plus v1 Tube.ipa"], await Listed(id));

        Assert.Equal(200, await Decide(admin, held.Id, new { approve = false, reason = "Not wanted" }));
        // Withdrawn with the decision, not after the days a removed listing stays.
        Assert.Equal(["App.ipa"], await Links(id));
        await Fetch(id);
        Assert.Equal(["App.ipa"], await Links(id));
        Assert.Equal(["My App v1 App.ipa"], await Listed(id));
        Assert.Equal(("Rejected", "Not wanted"), (await Records(id))["v1/Tube.ipa"]);
    }

    /// <summary>The files the source offers whether or not it lists them now: what the grace period of a removed listing publishes.</summary>
    private async Task<string[]> Links(long id)
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        return (await c.QueryAsync<string>("SELECT SUBSTRING_INDEX(Url, '/', -1) FROM DownloadLinks WHERE SourceId = @id AND RetiredAt IS NULL ORDER BY 1", new { id })).ToArray();
    }

    [MySqlFact]
    public async Task A_listed_app_that_becomes_doubtful_is_withdrawn_with_its_older_files()
    {
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App")), ("Tube.ipa", Ipa(_vendor + ".tube", "Tube"))));
        await Fetch(id);
        Assert.Equal(["App.ipa", "Tube.ipa"], await Links(id));

        Serve("/latest", Release("v2", ("App2.ipa", Ipa(_vendor + ".app", "App")), ("Tube2.ipa", Ipa(_vendor + ".tube", "YouTube Plus"))));
        await Fetch(id);
        Assert.Equal(["App.ipa", "App2.ipa"], await Links(id));
    }

    [MySqlFact]
    public async Task A_held_edition_with_the_own_apps_id_can_be_approved_and_rejected()
    {
        var id = await AddSource("/latest", _vendor + ".app", "App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App")),
            ("Gold.ipa", Ipa(_vendor + ".app", "Gold", "Payload/A.app/Frameworks/CydiaSubstrate.framework/CydiaSubstrate"))));
        await Fetch(id);
        Assert.Equal(["App.ipa"], await Links(id));

        using var factory = new HostFactory(db);
        using var admin = AdminTestData.Client(factory, "op", "Operator");
        var held = Assert.Single((await admin.GetFromJsonAsync<Page<AppFileDto>>($"{AdminTestData.Base}/app-files?state=Quarantined&source={id}"))!.Items);
        Assert.False(held.OwnApp);
        async Task Decide(bool approve)
        {
            var answer = await admin.PostAsJsonAsync($"{AdminTestData.Base}/app-files/{held.Id}/decision", new { approve, reason = "Looked at it" });
            Assert.Equal(200, (int)answer.StatusCode);
            await Fetch(id);
        }

        await Decide(true);
        Assert.Equal(["App.ipa", "Gold.ipa"], await Links(id));
        await Decide(false);
        Assert.Equal(["App.ipa"], await Links(id));
        Assert.Equal("Listed", (await Records(id))["v1/App.ipa"].State);
    }

    [MySqlFact]
    public async Task Apple_TV_builds_are_held_and_the_iphone_build_of_the_same_app_is_listed()
    {
        var id = await AddSource("/latest", _vendor + ".my_app", "App", "Old-name.ipa");
        Serve("/latest", Release("v1", ("A-tv.ipa", Built(_vendor + ".my_app", "App", "AppleTVOS")), ("B-ios.ipa", Built(_vendor + ".my_app", "App", "iPhoneOS")),
            ("C-tv.ipa", Built(_vendor + ".tv", "App TV", "AppleTVOS"))));
        await Fetch(id);
        Assert.Equal(["B-ios.ipa"], await Links(id));
        Assert.Contains("Apple TV", (await Records(id))["v1/C-tv.ipa"].Reason);
    }

    [MySqlFact]
    public async Task A_copy_of_another_projects_app_is_held_although_a_list_points_to_the_copy()
    {
        var list = await AdminTestData.SourceAsync(db.Db);
        async Task Offered(string bundle, params string[] urls)
        {
            var variant = await AdminTestData.VariantAsync(db.Db, await AdminTestData.AppAsync(db.Db, bundle), "x");
            foreach (var url in urls)
            {
                var (_, link) = await AdminTestData.ObservationAsync(db.Db, variant, list, url.GetHashCode().ToString(System.Globalization.CultureInfo.InvariantCulture));
                await using var c = await db.Db.OpenAsync(CancellationToken.None);
                await c.ExecuteAsync("UPDATE DownloadLinks SET Url = @url, UrlHash = @hash WHERE Id = @link", new { url, hash = UrlCanonicalizer.Hash(url), link });
            }
        }

        var copied = "com.v" + Guid.NewGuid().ToString("N")[..10] + ".copied";
        var known = "com.v" + Guid.NewGuid().ToString("N")[..10] + ".known";
        await Offered(copied, Url("v0", "Copied.ipa"), "https://github.com/official/copied/releases/download/v1/Copied.ipa");
        await Offered(known, "https://proxy.example/" + Url("v0", "Known.ipa"), $"https://github.com/{_repo.Split('/')[0]}/second/releases/download/v1/Known.ipa");

        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App")), ("Copied.ipa", Ipa(copied, "Copied")), ("Known.ipa", Ipa(known, "Known"))));
        await Fetch(id);
        Assert.Equal(["App.ipa", "Known.ipa"], await Links(id));
        Assert.Equal("Quarantined", (await Records(id))["v1/Copied.ipa"].State);
    }

    [MySqlFact]
    public async Task A_sign_of_added_code_holds_a_new_app_and_is_shown_on_the_own_app()
    {
        const string added = "Payload/A.app/Frameworks/SatellaJailed.dylib";
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App", added)), ("New.ipa", Ipa(_vendor + ".new", "New", added)),
            ("Fine.ipa", Ipa(_vendor + ".fine", "Fine"))));
        await Fetch(id);
        Assert.Equal(["Fine v1 Fine.ipa", "My App v1 App.ipa"], await Listed(id));

        using var factory = new HostFactory(db);
        using var admin = AdminTestData.Client(factory, "op", "Operator");
        var signs = (await admin.GetFromJsonAsync<Page<AppFileDto>>($"{AdminTestData.Base}/app-files?signs=true&source={id}"))!.Items;
        Assert.Equal(["App.ipa Listed", "New.ipa Quarantined"], signs.Select(f => $"{f.FileName} {f.State}").Order(StringComparer.Ordinal));
        Assert.All(signs, f => Assert.Contains("SatellaJailed.dylib", f.Sign));
        Assert.Null(Assert.Single((await admin.GetFromJsonAsync<Page<AppFileDto>>($"{AdminTestData.Base}/app-files?signs=false&source={id}"))!.Items).Sign);
    }

    [MySqlFact]
    public async Task A_file_that_cannot_be_opened_again_keeps_what_was_read()
    {
        var id = await AddSource("/latest", _vendor + ".app", "My App", "App.ipa");
        Serve("/latest", Release("v1", ("App.ipa", Ipa(_vendor + ".app", "App")), ("Fine.ipa", Ipa(_vendor + ".fine", "Fine"))));
        await Fetch(id);
        await using (var c = await db.Db.OpenAsync(CancellationToken.None))
        {
            await c.ExecuteAsync("UPDATE SourceAppFiles SET ReadDone = 0, Attempts = 0 WHERE SourceId = @id; DELETE FROM SourceParseState WHERE SourceId = @id", new { id });
        }

        _web.Pages.Remove(Url("v1", "Fine.ipa"), out _);
        await Fetch(id);
        Assert.Equal(["Fine v1 Fine.ipa", "My App v1 App.ipa"], await Listed(id));
    }

    private static byte[] Built(string bundle, string name, string platform) => IconFixtures.Ipa([("Payload/A.app/Info.plist", IconFixtures.XmlInfo(
        $"<key>CFBundleIdentifier</key><string>{bundle}</string><key>CFBundleDisplayName</key><string>{name}</string>"
        + $"<key>CFBundleShortVersionString</key><string>1.0</string><key>CFBundleSupportedPlatforms</key><array><string>{platform}</string></array>"))]);

    [MySqlFact]
    public async Task An_Apple_TV_build_gives_way_at_once_when_the_iphone_build_is_there()
    {
        var id = await AddSource("/latest", _vendor + ".app", "App", "App-tv.ipa");
        Serve("/latest", Release("v1", ("App-tv.ipa", Built(_vendor + ".app", "App", "AppleTVOS"))));
        await Fetch(id);
        Assert.Equal(["App-tv.ipa"], await Links(id));

        Serve("/latest", Release("v1", ("App-tv.ipa", Built(_vendor + ".app", "App", "AppleTVOS")), ("App-ios.ipa", Built(_vendor + ".app", "App", "iPhoneOS"))));
        await Fetch(id);
        Assert.Equal(["App-ios.ipa"], await Links(id));
    }
}
