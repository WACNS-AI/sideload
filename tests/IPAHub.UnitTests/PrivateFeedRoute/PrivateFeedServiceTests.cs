using System.Text;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.PrivateFeedRoute;

public sealed class PrivateFeedServiceTests
{
    private const string BaseUrl = "https://hub.test";
    private const string RepositoryIdentifier = "com.example.hub";
    private const long SourceId = 42;

    private static readonly DateTimeOffset Now = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);

    private sealed class FakeTokenStore : ISourceFeedTokenStore
    {
        public Dictionary<string, SourceRecord> ByHash { get; } = new(StringComparer.Ordinal);
        public List<string> Lookups { get; } = [];

        public Task<SourceRecord?> FindByFeedTokenHashAsync(string tokenHash, CancellationToken ct)
        {
            Lookups.Add(tokenHash);
            return Task.FromResult(ByHash.GetValueOrDefault(tokenHash));
        }
    }

    private sealed class FakeReader : IPrivateFeedReader
    {
        public PrivateFeedCatalog? Catalog { get; set; }
        public List<long> Loads { get; } = [];

        public Task<PrivateFeedCatalog?> LoadAsync(long sourceId, DateTimeOffset now, CancellationToken ct)
        {
            Loads.Add(sourceId);
            return Task.FromResult(Catalog);
        }
    }

    /// <summary>Keeps the formatted message and every structured value of each log call.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Lines { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var sb = new StringBuilder(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
                foreach (var (k, v) in values) sb.Append(' ').Append(k).Append('=').Append(v);
            Lines.Add(sb.ToString());
        }
    }

    private sealed class Harness
    {
        public FakeTokenStore Store { get; } = new();
        public FakeReader Reader { get; } = new();
        public CapturingLogger<PrivateFeedService> Log { get; } = new();
        public PrivateFeedService Service { get; }

        public Harness(Action<PublicationOptions>? configure = null)
        {
            var publication = new PublicationOptions { BaseUrl = BaseUrl + "/", RepositoryIdentifier = RepositoryIdentifier };
            configure?.Invoke(publication);
            ICatalogExporter[] exporters =
            [
                new AltStoreExporter(), new SideStoreExporter(), new LiveContainerExporter(), new FeatherExporter(), new ESignExporter(),
                new KSignExporter(), new ScarletExporter(),
            ];
            Service = new PrivateFeedService(Store, Reader, exporters,
                Options.Create(publication), new FakeTimeProvider(Now), Log);
        }

        /// <summary>A token registered for <paramref name="source"/> and a catalog for the reader.</summary>
        public string Register(SourceRecord source)
        {
            var token = PrivateFeedToken.Generate().Token;
            Store.ByHash[PrivateFeedToken.Hash(token)] = source;
            Reader.Catalog = Catalog(source);
            return token;
        }
    }

    private static SourceRecord Source(SourceVisibility visibility = SourceVisibility.Unlisted, SourceStatus status = SourceStatus.Active,
        RightsState rights = RightsState.Permitted, TrustState trust = TrustState.Unreviewed) => new()
    {
        Id = SourceId,
        Name = "Private Source Marker",
        CanonicalUrl = "https://upstream.example.com/source.json",
        Format = SourceFormat.AltStore,
        Status = status,
        TrustState = trust,
        RightsState = rights,
        Visibility = visibility,
        CreatedAt = Now.AddDays(-10),
        UpdatedAt = Now.AddDays(-1),
    };

    private static PrivateFeedCatalog Catalog(SourceRecord source)
    {
        var version = new ExportVersion(7, "1.2", null, Now.AddDays(-2), "https://dl.example.com/app.ipa", 1234, "15.0",
            new string('a', 64), "Fixes", source.Id, Now.AddDays(-3));
        var app = new ExportApp
        {
            ApplicationId = 1,
            VariantId = 2,
            Name = "Stated App",
            BundleId = "com.example.app",
            Developer = "Stated Dev",
            Description = "Stated description",
            IconUrl = "https://img.example.com/icon.png",
            Category = AppCategory.Utilities,
            VariantLabel = "Stated App",
            SourceIds = [source.Id],
            Versions = [version],
            UpdatedAt = version.ReleaseDate!.Value,
        };
        return new PrivateFeedCatalog(source, new CatalogSnapshot(5, Now, [app],
            [new ExportSource(source.Id, source.Name, source.CanonicalUrl, source.Format, source.Status, source.TrustState, null, 1, null)]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ihf_0123")]
    [InlineData("ihf_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdeg")]
    [InlineData("ihf_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [InlineData("ihf_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef0")]
    [InlineData(" ihf_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcde")]
    [InlineData("xyz_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public async Task A_malformed_token_never_reaches_the_store(string? token)
    {
        var h = new Harness();
        var result = await h.Service.GetAsync(token, InstallerKeys.AltStore, CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.NotFound, result.Status);
        Assert.Empty(result.Body);
        Assert.Empty(h.Store.Lookups);
        Assert.Empty(h.Reader.Loads);
    }

    [Fact]
    public async Task The_store_is_asked_for_the_hash_only()
    {
        var h = new Harness();
        var token = h.Register(Source());
        var result = await h.Service.GetAsync(token.ToUpperInvariant(), InstallerKeys.AltStore,
            CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.Ok, result.Status);
        var lookup = Assert.Single(h.Store.Lookups);
        Assert.Equal(PrivateFeedToken.Hash(token), lookup);
        Assert.DoesNotContain(token[PrivateFeedToken.Marker.Length..], lookup, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task An_unknown_token_is_not_found()
    {
        var h = new Harness();
        h.Register(Source());
        var other = PrivateFeedToken.Generate().Token;
        var result = await h.Service.GetAsync(other, InstallerKeys.AltStore, CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.NotFound, result.Status);
        Assert.Single(h.Store.Lookups);
        Assert.Empty(h.Reader.Loads);
    }

    public static TheoryData<SourceVisibility, SourceStatus, RightsState, TrustState> Refused => new()
    {
        { SourceVisibility.Listed, SourceStatus.Active, RightsState.Permitted, TrustState.Unreviewed },
        { SourceVisibility.Unlisted, SourceStatus.Active, RightsState.Unknown, TrustState.Unreviewed },
        { SourceVisibility.Unlisted, SourceStatus.Active, RightsState.Revoked, TrustState.Unreviewed },
        { SourceVisibility.Unlisted, SourceStatus.PendingApproval, RightsState.Permitted, TrustState.Unreviewed },
        { SourceVisibility.Unlisted, SourceStatus.Disabled, RightsState.Permitted, TrustState.Unreviewed },
        { SourceVisibility.Unlisted, SourceStatus.Active, RightsState.Permitted, TrustState.Quarantined },
        { SourceVisibility.Unlisted, SourceStatus.Active, RightsState.Permitted, TrustState.Blocked },
    };

    [Theory]
    [MemberData(nameof(Refused))]
    public async Task A_listed_source_or_one_failing_the_rights_rule_is_not_found(SourceVisibility visibility, SourceStatus status, RightsState rights,
        TrustState trust)
    {
        var h = new Harness();
        var token = h.Register(Source(visibility, status, rights, trust));
        var result = await h.Service.GetAsync(token, InstallerKeys.AltStore, CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.NotFound, result.Status);
        Assert.Empty(h.Reader.Loads);
    }

    [Theory]
    [InlineData("")]
    [InlineData("nope")]
    [InlineData("altstore-full")]
    [InlineData("repo")]
    [InlineData("alt store")]
    public async Task An_unknown_installer_is_not_found(string installer)
    {
        var h = new Harness();
        var token = h.Register(Source());
        var result = await h.Service.GetAsync(token, installer, CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.NotFound, result.Status);
        Assert.Empty(h.Reader.Loads);
    }

    [Fact]
    public async Task A_source_the_reader_refuses_is_not_found()
    {
        var h = new Harness();
        var token = h.Register(Source());
        h.Reader.Catalog = null;
        var result = await h.Service.GetAsync(token, InstallerKeys.AltStore, CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.NotFound, result.Status);
        Assert.Equal([SourceId], h.Reader.Loads);
    }

    public static TheoryData<string> Installers()
    {
        var data = new TheoryData<string>();
        foreach (var i in InstallerKeys.All) data.Add(i);
        return data;
    }

    [Theory]
    [MemberData(nameof(Installers))]
    public async Task Every_installer_gets_its_format_with_the_private_url_and_identity(string installer)
    {
        var h = new Harness();
        var token = h.Register(Source());
        var result = await h.Service.GetAsync(token, installer, CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.Ok, result.Status);
        Assert.Equal(1, result.Entries);

        var text = Encoding.UTF8.GetString(result.Body);
        Assert.DoesNotContain("/repo.", text, StringComparison.Ordinal);
        Assert.DoesNotContain("/custom/", text, StringComparison.Ordinal);
        Assert.Contains("Stated App", text, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(result.Body);
        var root = doc.RootElement;
        var url = PrivateFeedRoutes.Url(BaseUrl, token, installer);
        if (root.TryGetProperty("sourceURL", out var sourceUrl)) Assert.Equal(url, sourceUrl.GetString());
        if (root.TryGetProperty("identifier", out var identifier))
            Assert.Equal($"{RepositoryIdentifier}.private.{SourceId}.{installer}", identifier.GetString());
        if (root.TryGetProperty("name", out var name)) Assert.Equal("Private Source Marker", name.GetString());
        if (root.TryGetProperty("website", out var website)) Assert.Equal(BaseUrl, website.GetString());
        // The formats with a source document all name the URL they are served from.
        if (installer != InstallerKeys.Scarlet) Assert.True(root.TryGetProperty("sourceURL", out _), installer + " has no sourceURL");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Without_a_repository_description_the_altstore_family_still_gets_a_subtitle(string? description)
    {
        // Without a subtitle AltStore and SideStore show the stored source URL, which carries the token.
        var h = new Harness(o => o.Description = description);
        var token = h.Register(Source());
        foreach (var installer in new[] { InstallerKeys.AltStore, InstallerKeys.SideStore })
        {
            var result = await h.Service.GetAsync(token, installer, CancellationToken.None);
            Assert.Equal(PrivateFeedStatus.Ok, result.Status);
            using var doc = JsonDocument.Parse(result.Body);
            Assert.True(doc.RootElement.TryGetProperty("subtitle", out var subtitle), installer + " has no subtitle");
            Assert.Equal("Private Source Marker", subtitle.GetString());
        }

        Assert.Equal("Private Source Marker", PrivateFeedService.Identity(new PublicationOptions { Description = description }, Source(), InstallerKeys.ESign).Description);
    }

    [Fact]
    public void A_set_repository_description_is_the_private_feeds_description()
    {
        var identity = PrivateFeedService.Identity(new PublicationOptions { Description = "Hub text" }, Source(), InstallerKeys.AltStore);
        Assert.Equal("Hub text", identity.Description);
    }

    [Theory]
    [InlineData(InstallerKeys.AltStore)]
    [InlineData(InstallerKeys.SideStore)]
    [InlineData(InstallerKeys.Feather)]
    public async Task A_private_feed_shows_its_apps_own_icon_not_the_site_logo(string installer)
    {
        var h = new Harness();
        var result = await h.Service.GetAsync(h.Register(Source()), installer, CancellationToken.None);
        using var doc = JsonDocument.Parse(result.Body);
        Assert.Equal("https://img.example.com/icon.png", doc.RootElement.GetProperty("iconURL").GetString());
    }

    [Fact]
    public async Task The_installer_is_matched_ignoring_case_and_spaces_and_the_url_uses_the_canonical_token()
    {
        var h = new Harness();
        var token = h.Register(Source());
        var result = await h.Service.GetAsync(token.ToUpperInvariant(), " AltStore ",
            CancellationToken.None);
        Assert.Equal(PrivateFeedStatus.Ok, result.Status);
        using var doc = JsonDocument.Parse(result.Body);
        Assert.Equal(PrivateFeedRoutes.Url(BaseUrl, token, InstallerKeys.AltStore), doc.RootElement.GetProperty("sourceURL").GetString());
    }

    [Fact]
    public async Task Nothing_secret_is_logged()
    {
        var h = new Harness();
        var token = h.Register(Source());
        Assert.Equal(PrivateFeedStatus.Ok, (await h.Service.GetAsync(token, InstallerKeys.Feather, CancellationToken.None)).Status);
        Assert.Equal(PrivateFeedStatus.NotFound, (await h.Service.GetAsync(PrivateFeedToken.Generate().Token, InstallerKeys.Feather, CancellationToken.None)).Status);
        var line = Assert.Single(h.Log.Lines);
        Assert.Contains("42", line, StringComparison.Ordinal);
        Assert.Contains("feather", line, StringComparison.Ordinal);
        Assert.DoesNotContain(token, line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PrivateFeedToken.PrefixOf(token), line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(PrivateFeedToken.Hash(token), line, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/private/", line, StringComparison.Ordinal);
    }

    [Fact]
    public void The_result_never_prints_its_body()
    {
        var r = new PrivateFeedResult(PrivateFeedStatus.Ok, Encoding.UTF8.GetBytes("{\"sourceURL\":\"secret\"}"), 1);
        Assert.DoesNotContain("secret", r.ToString(), StringComparison.Ordinal);
    }
}
