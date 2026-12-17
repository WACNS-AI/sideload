using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.IntegrationTests.Api;
using IPAHub.IntegrationTests.Infrastructure;
using static IPAHub.IntegrationTests.Api.ApiSeed;

namespace IPAHub.IntegrationTests.ReadModels;

/// <summary>
/// The public read models publish what the exports publish (<see cref="IPAHub.Infrastructure.Persistence.CatalogReader"/>):
/// retired download links (<c>DownloadLinks.RetiredAt</c>) are never shown nor make a version published, and display
/// metadata (subtitle, description, icon) is shown only while its provider (<c>Applications.DisplaySourceId</c>) is
/// publishable, a NULL provider being legacy metadata shown as is.
/// </summary>
public sealed class PublishedDisplayAndLinkTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    private readonly ApiSeed _seed = new(db);

    private static Task<Page<VersionDto>?> VersionsAsync(ReadModelHarness h, long id) =>
        h.Catalog.GetVersionsAsync(VersionsQuery.Parse(id, null, null, null), CancellationToken.None);

    [MySqlFact]
    public async Task Retired_links_are_never_listed_and_a_version_with_only_retired_links_is_not_published()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var src = await _seed.SourceAsync($"Retire {t}", RightsState.Permitted);
        var bundle = $"com.{t}.retired";
        await _seed.ObserveAsync(src, Listing(bundle, $"{t} Retired", versions: Version(bundle, "1.0", host: "old.example.com")));
        await Task.Delay(5);
        // The same version through a new URL: the old link is retired by the writer.
        await _seed.ObserveAsync(src, Listing(bundle, $"{t} Retired", versions: Version(bundle, "1.0", host: "new.example.com")));
        var id = await _seed.AppIdAsync(bundle);

        var versions = await VersionsAsync(h, id);
        Assert.NotNull(versions);
        var download = Assert.Single(Assert.Single(versions.Items).Downloads);
        Assert.Contains("new.example.com", download.Url, StringComparison.Ordinal);

        // Only retired links left: the version, and with it the application, is not published.
        await h.ExecuteAsync("UPDATE DownloadLinks SET RetiredAt = UTC_TIMESTAMP(6) WHERE SourceId = @src", new { src });
        await h.BumpRevisionAsync();
        Assert.Null(await VersionsAsync(h, id));
        Assert.Null(await h.Catalog.GetAppAsync(id, CancellationToken.None));
        Assert.Empty((await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: bundle, searchRequired: true), CancellationToken.None)).Items);
        Assert.DoesNotContain((await h.Catalog.UpdatesAsync(UpdatesQuery.Parse(null, "30", null, "200"), CancellationToken.None)).Items,
            u => u.AppId == id);
    }

    [MySqlFact]
    public async Task Display_metadata_of_a_provider_that_is_not_publishable_is_not_shown()
    {
        using var h = new ReadModelHarness(db);
        var t = Token();
        var provider = await _seed.SourceAsync($"Provider {t}", RightsState.Permitted);
        var other = await _seed.SourceAsync($"Other {t}", RightsState.Permitted);
        var bundle = $"com.{t}.display";
        await _seed.ObserveAsync(provider, Listing(bundle, $"{t} Display") with { Subtitle = "Provider subtitle" });
        await _seed.ObserveAsync(other, Listing(bundle, $"{t} Display", description: "Other description") with { Subtitle = "Other subtitle" });
        var id = await _seed.AppIdAsync(bundle);

        async Task AssertShownAsync(bool shown)
        {
            var detail = await h.Catalog.GetAppAsync(id, CancellationToken.None);
            Assert.NotNull(detail);
            Assert.Equal($"{t} Display", detail.Name);
            var summary = Assert.Single((await h.Catalog.ListAppsAsync(AppListQuery.Parse(q: bundle, searchRequired: true), CancellationToken.None)).Items);
            var update = Assert.Single((await h.Catalog.UpdatesAsync(UpdatesQuery.Parse(null, "30", null, "200"), CancellationToken.None)).Items,
                u => u.AppId == id);
            if (shown)
            {
                Assert.Equal("Provider subtitle", detail.Subtitle);
                Assert.Equal($"Description of {t} Display", detail.Description);
                Assert.Equal($"https://img.example.com/{bundle}.png", detail.IconUrl);
                Assert.Equal("Provider subtitle", summary.Subtitle);
                Assert.Equal($"https://img.example.com/{bundle}.png", summary.IconUrl);
                Assert.Equal($"https://img.example.com/{bundle}.png", update.IconUrl);
            }
            else
            {
                Assert.Null(detail.Subtitle);
                Assert.Null(detail.Description);
                Assert.Null(detail.IconUrl);
                Assert.Null(summary.Subtitle);
                Assert.Null(summary.IconUrl);
                Assert.Null(update.IconUrl);
            }
        }

        // The first publishable source supplied the metadata; the second only fills unknown fields.
        await AssertShownAsync(shown: true);

        // The provider loses its rights: the application stays published through the other source, without the
        // provider's subtitle, description and icon.
        await h.ExecuteAsync("UPDATE Sources SET RightsState = 'Unknown' WHERE Id = @provider", new { provider });
        await h.BumpRevisionAsync();
        await AssertShownAsync(shown: false);

        // A provider that no longer exists is not publishable either.
        await h.ExecuteAsync("UPDATE Applications SET DisplaySourceId = (SELECT MAX(Id) + 1000 FROM Sources) WHERE Id = @id", new { id });
        await h.BumpRevisionAsync();
        await AssertShownAsync(shown: false);

        // No recorded provider: legacy metadata, shown as is.
        await h.ExecuteAsync("UPDATE Applications SET DisplaySourceId = NULL WHERE Id = @id", new { id });
        await h.BumpRevisionAsync();
        await AssertShownAsync(shown: true);

        // The provider publishable again: shown.
        await h.ExecuteAsync("UPDATE Applications SET DisplaySourceId = @provider WHERE Id = @id", new { id, provider });
        await h.ExecuteAsync("UPDATE Sources SET RightsState = 'Permitted' WHERE Id = @provider", new { provider });
        await h.BumpRevisionAsync();
        await AssertShownAsync(shown: true);
    }
}
