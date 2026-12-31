using System.Net;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Sources;
using IPAHub.Domain;
using IPAHub.Infrastructure.Icons;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Storage;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.UnitTests.Icons;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace IPAHub.IntegrationTests.Icons;

/// <summary>Icons read from app files (ADR 0015): what is remembered per source, how they are served, and the migration
/// that removes the account pictures shown before.</summary>
public sealed class AppIconTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IDisposable
{
    private readonly string _storage = Path.Combine(Path.GetTempPath(), "ipahub-icons-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(_storage, recursive: true); } catch (IOException) { }
    }

    /// <summary>Serves one file with range support; or fails as told.</summary>
    private sealed class Fetcher : ISafeFetcher
    {
        public byte[] File { get; set; } = [];
        public (string Code, bool Permanent)? Error { get; set; }
        public int Calls { get; private set; }

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            Calls++;
            if (Error is { } e) return Task.FromResult(new FetchResponse { Status = FetchStatus.Failed, ErrorCode = e.Code, Permanent = e.Permanent });
            var from = (int)request.Range!.Value.From;
            var body = File[from..(int)Math.Min(File.Length, from + request.Range.Value.Length)];
            return Task.FromResult(new FetchResponse { Status = FetchStatus.Ok, HttpStatus = 206, Body = body, ContentHash = "x", TotalLength = File.Length });
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) => throw new NotSupportedException();
    }

    private static byte[] Ipa(bool icon = true) => icon
        ? IconFixtures.Ipa(("Payload/A.app/Info.plist", IconFixtures.BinaryInfo), ("Payload/A.app/AppIcon60x60@2x.png", IconFixtures.ApplePng))
        : IconFixtures.Ipa(("Payload/A.app/Info.plist", IconFixtures.BinaryInfo));

    private static ParsedVersion Version(string tag, long? size = 1) =>
        new(tag, null, null, $"https://github.com/example-org/app/releases/download/{tag}/a.ipa", size, null, null, null);

    private Task<long> AddSource(string? icon = null) => new SourceRepository(db.Db).InsertAsync(new SourceRecord
    {
        Name = "App",
        CanonicalUrl = $"https://api.github.com/repos/example-org/{Guid.NewGuid():N}/releases",
        Format = SourceFormat.GitHubReleases,
        Status = SourceStatus.Active,
        RightsState = RightsState.Permitted,
        IconUrl = icon,
        CreatedAt = DateTimeOffset.UtcNow,
    }, CancellationToken.None);

    private AppIconReader Reader(Fetcher fetcher) => new(db.Db, fetcher, new AppIconFiles(Options.Create(new StorageOptions { Root = _storage })),
        Options.Create(new PublicationOptions { BaseUrl = "https://sideload.example/" }), TimeProvider.System, NullLogger<AppIconReader>.Instance);

    [MySqlFact]
    public async Task An_icon_is_read_once_per_file_and_kept_when_a_later_file_has_none()
    {
        var id = await AddSource();
        var fetcher = new Fetcher { File = Ipa() };
        var reader = Reader(fetcher);

        var first = await reader.ReadAsync(id, Version("v1"), CancellationToken.None);
        Assert.Matches(@"^https://sideload\.example/icons/[0-9a-f]{64}\.png$", first.Url);
        Assert.False(first.Retry);
        var calls = fetcher.Calls;
        Assert.Equal(first, await reader.ReadAsync(id, Version("v1"), CancellationToken.None));
        Assert.Equal(calls, fetcher.Calls);

        fetcher.File = Ipa(icon: false);
        Assert.Equal(first, await reader.ReadAsync(id, Version("v2"), CancellationToken.None));
        Assert.True(fetcher.Calls > calls);
        calls = fetcher.Calls;
        // The same address with another size is another file.
        await reader.ReadAsync(id, Version("v2", size: 2), CancellationToken.None);
        Assert.True(fetcher.Calls > calls);
    }

    [MySqlFact]
    public async Task A_file_without_an_icon_or_that_is_damaged_is_not_read_again()
    {
        foreach (var file in new[] { Ipa(icon: false), new byte[700] })
        {
            var id = await AddSource();
            var fetcher = new Fetcher { File = file };
            Assert.Equal(new AppIconResult(null, false), await Reader(fetcher).ReadAsync(id, Version("v1"), CancellationToken.None));
            var calls = fetcher.Calls;
            Assert.Equal(new AppIconResult(null, false), await Reader(fetcher).ReadAsync(id, Version("v1"), CancellationToken.None));
            Assert.Equal(calls, fetcher.Calls);
        }
    }

    [MySqlFact]
    public async Task An_unreachable_file_is_tried_a_limited_number_of_times()
    {
        var id = await AddSource();
        var fetcher = new Fetcher { Error = ("timeout", false) };
        for (var i = 1; i < AppIconReader.MaxAttempts; i++)
            Assert.Equal(new AppIconResult(null, true), await Reader(fetcher).ReadAsync(id, Version("v1"), CancellationToken.None));
        Assert.Equal(new AppIconResult(null, false), await Reader(fetcher).ReadAsync(id, Version("v1"), CancellationToken.None));
        Assert.Equal(AppIconReader.MaxAttempts, fetcher.Calls);
        await Reader(fetcher).ReadAsync(id, Version("v1"), CancellationToken.None);
        Assert.Equal(AppIconReader.MaxAttempts, fetcher.Calls);

        // A new release starts over; a refusal is final at once.
        fetcher.Error = ("http_404", true);
        Assert.False((await Reader(fetcher).ReadAsync(id, Version("v2"), CancellationToken.None)).Retry);
    }

    [MySqlFact]
    public async Task Icons_are_served_as_images_that_never_go_stale()
    {
        using var factory = new HostFactory(db);
        using var client = factory.CreateClient();
        var png = IPAHub.Application.Icons.IconPng.Normalize(IconFixtures.ApplePng)!;
        var hash = await factory.Services.GetRequiredService<AppIconFiles>().SaveAsync(png, CancellationToken.None);

        using var res = await client.GetAsync($"/icons/{hash}.png");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("image/png", res.Content.Headers.ContentType?.ToString());
        Assert.Equal(TimeSpan.FromDays(365), res.Headers.CacheControl?.MaxAge);
        Assert.Equal("nosniff", Assert.Single(res.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(png, await res.Content.ReadAsByteArrayAsync());

        foreach (var path in new[] { $"/icons/{new string('0', 64)}.png", $"/icons/{hash.ToUpperInvariant()}.png", "/icons/..%2f..%2fkeys.png", "/icons/x.png" })
        {
            using var missing = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        }
    }

    [MySqlFact]
    public async Task The_migration_removes_account_pictures_and_nothing_else()
    {
        const string picture = "https://github.com/example-org.png", real = "https://example.org/icon.png";
        var github = await AddSource(picture);
        var other = await AddSource(picture);
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE Sources SET Format = 'AltStore' WHERE Id = @other", new { other });
        async Task<long> App(string icon, long display, long? own) => await c.ExecuteScalarAsync<long>("""
            INSERT INTO Applications (CanonicalBundleId, Name, IconUrl, Category, DisplaySourceId, IconSourceId, CreatedAt, UpdatedAt)
            VALUES (@bundle, 'A', @icon, 'Unknown', @display, @own, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)); SELECT LAST_INSERT_ID();
            """, new { bundle = "org.example.x" + Guid.NewGuid().ToString("N"), icon, display, own });
        var shown = await App(picture, github, null);
        var filled = await App(picture, other, github);
        var kept = await App(real, github, null);
        var stated = await App(picture, github, other); // a list states this picture itself

        foreach (var statement in MigrationRunner.Split(MigrationRunner.LoadEmbedded().Single(m => m.Name.Contains("0200", StringComparison.Ordinal)).Sql).Skip(1))
            await c.ExecuteAsync(statement);

        async Task<string?> Icon(long id) => await c.ExecuteScalarAsync<string?>("SELECT IconUrl FROM Applications WHERE Id = @id", new { id });
        Assert.Equal((null, null, real, picture), (await Icon(shown), await Icon(filled), await Icon(kept), await Icon(stated)));
        Assert.Null(await c.ExecuteScalarAsync<string?>("SELECT IconUrl FROM Sources WHERE Id = @github", new { github }));
        Assert.Equal(picture, await c.ExecuteScalarAsync<string?>("SELECT IconUrl FROM Sources WHERE Id = @other", new { other }));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM Sources WHERE Id = @github AND NextRunAt <= UTC_TIMESTAMP(6) + INTERVAL 3 HOUR", new { github }));
    }

    [MySqlFact]
    public async Task The_second_migration_removes_account_pictures_of_every_source_and_parses_their_sources_again()
    {
        var list = await AddSource();
        var untouched = await AddSource();
        var state = new IngestionStateStore(db.Db);
        foreach (var id in new[] { list, untouched }) await state.SaveParseFingerprintAsync(id, new string('a', 64), "x", DateTimeOffset.UtcNow, CancellationToken.None);
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        async Task<long> App(string icon, long source)
        {
            var app = await c.ExecuteScalarAsync<long>("""
                INSERT INTO Applications (CanonicalBundleId, Name, IconUrl, Category, DisplaySourceId, CreatedAt, UpdatedAt)
                VALUES (@bundle, 'A', @icon, 'Unknown', @source, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6)); SELECT LAST_INSERT_ID();
                """, new { bundle = "org.example.y" + Guid.NewGuid().ToString("N"), icon, source });
            await c.ExecuteAsync("""
                INSERT INTO Variants (ApplicationId, VariantKey, Label, CreatedAt, UpdatedAt) VALUES (@app, 'a', 'A', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO Versions (VariantId, VersionRaw, FirstSeenAt, LastSeenAt) VALUES (LAST_INSERT_ID(), '1', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                INSERT INTO VersionSources (VersionId, SourceId, FirstSeenAt, LastSeenAt) VALUES (LAST_INSERT_ID(), @source, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6));
                """, new { app, source });
            return app;
        }

        string[] pictures = ["https://github.com/a-b.png", "https://github.com/a.png?size=512", "https://avatars.githubusercontent.com/u/1?v=4"];
        string[] icons = ["https://github.com/a/b/raw/main/icon.png", "https://example.org/avatar.png"];
        var gone = new List<long>();
        foreach (var url in pictures) gone.Add(await App(url, list));
        var kept = new List<long>();
        foreach (var url in icons) kept.Add(await App(url, untouched));

        const string clean = "SELECT Revision FROM CatalogState WHERE Id = 1 AND DirtySince IS NULL";
        await c.ExecuteAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
        var revision = await c.ExecuteScalarAsync<long>("SELECT Revision FROM CatalogState WHERE Id = 1");
        async Task Migrate()
        {
            foreach (var statement in MigrationRunner.Split(MigrationRunner.LoadEmbedded().Single(m => m.Name.Contains("0210", StringComparison.Ordinal)).Sql))
                await c.ExecuteAsync(statement);
        }

        await Migrate();
        // The published feeds are built again without the pictures; with nothing to remove the catalog stays clean.
        Assert.Equal(revision + 1, await c.ExecuteScalarAsync<long>("SELECT Revision FROM CatalogState WHERE Id = 1 AND DirtySince IS NOT NULL"));
        await c.ExecuteAsync("UPDATE CatalogState SET DirtySince = NULL WHERE Id = 1");
        await Migrate();
        Assert.Equal(revision + 1, await c.ExecuteScalarAsync<long>(clean));

        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(IconUrl) FROM Applications WHERE Id IN @gone", new { gone }));
        Assert.Equal(icons.Length, await c.ExecuteScalarAsync<int>("SELECT COUNT(IconUrl) FROM Applications WHERE Id IN @kept", new { kept }));
        Assert.Null(await state.GetParseFingerprintAsync(list, CancellationToken.None));
        Assert.NotNull(await state.GetParseFingerprintAsync(untouched, CancellationToken.None));
    }
}
