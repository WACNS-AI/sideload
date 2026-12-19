using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// The shared "Add to installer" block (contract 4.2; section 8, criteria 12 to 17) on a source page, its dialog on
/// /sources, and the remembered installer across pages.
/// <para>
/// Installer handoff on an iPhone is NOT covered by this suite. No test clicks an add link: a custom-scheme link is
/// only read (<c>href</c>), in headless Chromium, and the tests that do so end in <c>_browser_check_only</c>. Whether
/// AltStore, SideStore, LiveContainer, Feather or KSign open and accept the feed has to be checked on a device.
/// </para>
/// Feeds are stubbed (GET and HEAD of /custom/**) except in the one test that compares the count with the real
/// X-Entries header. On a catalog without sources each test asserts the honest empty directory instead.
/// <para>
/// Which rows of /sources get a direct "Add to {Installer}" link is the page's decision (the <c>direct</c> option of
/// <c>ui.feeds.quick</c>, contract 4.2): no test expects one on a row because of its position or its data. A row
/// is looked at for what it shows, and both outcomes are checked. The <c>…_with_stubbed_sources…</c> tests run the
/// same steps on lists whose first row, or every row, is an offline source without published apps.
/// </para>
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class InstallerBlockTests(BrowserFixture browser)
{
    private const string Panel = "#source-feed .feed-panel";
    private const string StorageKey = "ih-installer";
    /// <summary>What the block adds to the "empty" line of a feed limited to chosen sources (the source page).</summary>
    private const string SourceFeedEmptyNote = " A feed carries one link per version, so a version that another source also lists can appear under that source instead. A source that has been offline for a long time is left out of feeds.";

    [LiveFact]
    public async Task Source_page_block_offers_all_seven_installers_and_each_choice_updates_the_feed_url_and_the_links_around_it()
    {
        await using var s = await browser.OpenAsync();
        if (await OpenSourceAsync(s) is not { } source) return;
        var panel = s.Page.Locator(Panel);
        var select = panel.Locator("select[data-feed-installer]");

        Assert.Equal(InstallerInfo.All.Select(i => i.Key), await select.Locator("option").EvaluateAllAsync<string[]>("os => os.map(o => o.value)"));
        Assert.Equal(InstallerInfo.All.Select(i => i.Label), await select.Locator("option").EvaluateAllAsync<string[]>("os => os.map(o => o.textContent.trim())"));

        // What the block says before anything is chosen: what the feed contains, that it adds a feed, and that the
        // handoff itself is untested.
        var scope = Normalize(await panel.Locator(".feed-scope").InnerTextAsync());
        Assert.StartsWith("Adds a feed with ", scope, StringComparison.Ordinal);
        Assert.EndsWith(" to your installer. It does not install an app.", scope, StringComparison.Ordinal);
        Assert.Contains(Normalize(source.Name), scope, StringComparison.Ordinal);
        Assert.Contains("has not been tested on an iPhone", Normalize(await panel.InnerTextAsync()), StringComparison.Ordinal);
        Assert.Equal("Link formats were checked in a browser. Opening the installer from this button has not been tested on an iPhone.",
            Normalize(await panel.Locator(".feed-untested").InnerTextAsync()));

        foreach (var installer in InstallerInfo.All)
        {
            await select.SelectOptionAsync(installer.Key);
            var url = Feeds.OfSources(installer.Key, source.Id);
            var field = panel.Locator("input[data-feed-url]");
            await Assertions.Expect(field).ToHaveValueAsync(url);
            Assert.NotNull(await field.GetAttributeAsync("readonly"));
            // The page's own URL builder gives the same path form (never a query string).
            Assert.Equal(url, await s.Page.EvaluateAsync<string>("a => window.IPAHub.ui.feeds.url(a[0], { sources: [a[1]] })", new object[] { installer.Key, source.Id }));
            Assert.DoesNotContain('?', url);

            var json = panel.Locator("a[data-feed-json]");
            Assert.Equal(url, await json.GetAttributeAsync("href"));
            Assert.Equal("_blank", await json.GetAttributeAsync("target"));
            Assert.Contains("noopener", await json.GetAttributeAsync("rel") ?? "", StringComparison.Ordinal);

            var builder = new Uri(LiveSite.BaseUrl!, await panel.Locator("a[data-feed-builder]").GetAttributeAsync("href") ?? "");
            Assert.Equal("/builder", builder.AbsolutePath);
            Assert.Equal(source.Id.ToString(CultureInfo.InvariantCulture), Dom.Query(builder)["sources"]);
            Assert.Equal(installer.Key, Dom.Query(builder)["installer"]);

            // Exactly one add link for an installer with a scheme; none, and the reason, for ESign and Scarlet.
            Assert.Equal(installer.HasAddLink ? 1 : 0, await panel.Locator("a[data-feed-add]").CountAsync());
            if (installer.Scheme is null)
            {
                Assert.Equal($"{installer.Label} has no add link. Copy the URL and add it in {installer.Label}.",
                    Normalize(await panel.Locator(".feed-no-link").InnerTextAsync()));
            }
            else if (installer.HasAddLink)
            {
                await Assertions.Expect(panel.Locator(".feed-no-link")).ToBeHiddenAsync();
                // The fallback line sits with the add link and leads to that installer's instructions.
                var help = panel.Locator(".feed-help");
                Assert.Contains($"Nothing opened? Copy the URL and add it in {installer.Label}.", Normalize(await help.InnerTextAsync()), StringComparison.Ordinal);
                Assert.EndsWith("/install#install-" + installer.Key, await help.Locator("a").First.GetAttributeAsync("href") ?? "", StringComparison.Ordinal);
            }
            await Assertions.Expect(panel.Locator("button[data-feed-copy]")).ToBeEnabledAsync();
            // The choice is remembered as the bare key.
            Assert.Equal(installer.Key, await StoredAsync(s));
        }
        Problems.AssertNone("/source feed block", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Add_link_is_each_installers_scheme_followed_by_the_feed_url_browser_check_only()
    {
        await using var s = await browser.OpenAsync();
        if (await OpenSourceAsync(s) is not { } source) return;
        var panel = s.Page.Locator(Panel);

        foreach (var installer in InstallerInfo.All.Where(i => i.Scheme is not null))
        {
            await panel.Locator("select[data-feed-installer]").SelectOptionAsync(installer.Key);
            var url = Feeds.OfSources(installer.Key, source.Id);
            await Assertions.Expect(panel.Locator("input[data-feed-url]")).ToHaveValueAsync(url);
            var add = panel.Locator("a[data-feed-add]");
            if (!installer.HasAddLink)
            {
                // Feather and KSign read a raw https URL after /source/: a plain-http test site gets no link.
                Assert.Equal(0, await add.CountAsync());
                continue;
            }

            // altstore://source?url=, sidestore://source?url=, livecontainer://source?url= + encodeURIComponent(url);
            // feather://source/ and ksign://source/ + the raw URL.
            var encoded = await s.Page.EvaluateAsync<string>("u => encodeURIComponent(u)", url);
            var expected = installer.Scheme + (installer.PathBased ? url : encoded);
            Assert.Equal(expected, await add.GetAttributeAsync("href"));
            Assert.Equal(expected, installer.AddHref(url));
            Assert.StartsWith("Add to " + installer.Label, Normalize(await add.InnerTextAsync()), StringComparison.Ordinal);
            var box = await add.BoundingBoxAsync() ?? throw new Xunit.Sdk.XunitException($"The {installer.Label} add link is not laid out.");
            Assert.True(box.Height >= 43.5, $"The {installer.Label} add link is {box.Height:0.#} px high, expected 44");
        }
        // Reading href is all this test does: nothing was clicked, nothing was sent.
        Assert.Empty(s.BlockedWrites);
        Problems.AssertNone("/source add links", await Problems.RuntimeAsync(s));
    }

    /// <summary>
    /// Feather and KSign get an add link only for an https feed, so on a plain-http test site the test above can only
    /// see that there is none. Here the page's own <c>ui.feeds.addLink</c> is given the path-form feed URL of an https
    /// site, for every installer, and the <c>href</c> it builds is read: the format is checked in a browser whatever
    /// the scheme of the site under test. Nothing is added to the page and nothing is clicked.
    /// </summary>
    [LiveFact]
    public async Task Add_link_format_for_an_https_feed_is_each_installers_scheme_including_feather_and_ksign_browser_check_only()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/install");
        const string origin = "https://sideload.example";

        foreach (var installer in InstallerInfo.All)
        {
            var url = $"{origin}/custom/{installer.Key}/limit=1000_sources=12.json";
            var href = await s.Page.EvaluateAsync<string?>(
                "([key, url]) => { const a = window.IPAHub.ui.feeds.addLink(key, url); return a ? a.getAttribute('href') : null; }",
                new[] { installer.Key, url });
            if (installer.Scheme is null)
            {
                Assert.Null(href); // ESign and Scarlet: no add link exists
                continue;
            }
            var encoded = await s.Page.EvaluateAsync<string>("u => encodeURIComponent(u)", url);
            Assert.Equal(installer.Scheme + (installer.PathBased ? url : encoded), href);

            // The same feed over plain http: the encoded form still gets a link, Feather and KSign (raw URL) do not.
            var plain = "http://sideload.example" + url[origin.Length..];
            var plainHref = await s.Page.EvaluateAsync<string?>(
                "([key, url]) => { const a = window.IPAHub.ui.feeds.addLink(key, url); return a ? a.getAttribute('href') : null; }",
                new[] { installer.Key, plain });
            if (installer.PathBased) Assert.Null(plainHref);
            else Assert.StartsWith(installer.Scheme, plainHref, StringComparison.Ordinal);
        }
        Assert.Empty(s.BlockedWrites);
        Problems.AssertNone("/install add link formats", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task ESign_and_Scarlet_have_no_add_link_and_the_block_says_to_copy_the_url_browser_check_only()
    {
        await using var s = await browser.OpenAsync();
        if (await OpenSourceAsync(s) is not { } source) return;
        var panel = s.Page.Locator(Panel);

        foreach (var installer in InstallerInfo.All.Where(i => i.Scheme is null))
        {
            await panel.Locator("select[data-feed-installer]").SelectOptionAsync(installer.Key);
            await Assertions.Expect(panel.Locator("input[data-feed-url]")).ToHaveValueAsync(Feeds.OfSources(installer.Key, source.Id));
            Assert.Equal(0, await panel.Locator("a[data-feed-add]").CountAsync());
            Assert.Equal(0, await panel.Locator("a[href^=\"" + installer.Key + ":\"]").CountAsync());
            var reason = panel.Locator(".feed-no-link");
            await Assertions.Expect(reason).ToBeVisibleAsync();
            Assert.Equal($"{installer.Label} has no add link. Copy the URL and add it in {installer.Label}.", Normalize(await reason.InnerTextAsync()));
            // The URL can still be copied and opened.
            await Assertions.Expect(panel.Locator("button[data-feed-copy]")).ToBeEnabledAsync();
            Assert.Equal(Feeds.OfSources(installer.Key, source.Id), await panel.Locator("a[data-feed-json]").GetAttributeAsync("href"));
        }
        Problems.AssertNone("/source ESign and Scarlet", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Chosen_installer_is_stored_and_offered_first_on_sources_source_builder_install_and_app_pages()
    {
        await using var s = await browser.OpenAsync();
        if (await OpenSourceAsync(s) is not { } source) return;
        Assert.Null(await StoredAsync(s));

        await s.Page.Locator(Panel).Locator("select[data-feed-installer]").SelectOptionAsync("sidestore");
        Assert.True(await Dom.EventuallyAsync(async () => await StoredAsync(s) == "sidestore"), "Choosing SideStore did not store ih-installer=sidestore");

        // /sources: a row action is the direct link for the remembered installer, with the dialog one tap away; where
        // the page gives no row a direct link, the installer is the selected one in a row's dialog.
        await s.GotoAsync("/sources");
        await AssertOfferedOnSourceRowsAsync(s, InstallerInfo.Get("sidestore"));

        // /source/{id}: the block opens on it.
        await s.GotoAsync("/source/" + source.Id.ToString(CultureInfo.InvariantCulture));
        await Assertions.Expect(s.Page.Locator(Panel).Locator("select[data-feed-installer]")).ToHaveValueAsync("sidestore");

        // /builder: preselected.
        await s.GotoAsync("/builder");
        await Assertions.Expect(s.Page.Locator("#b-installer")).ToHaveValueAsync("sidestore");
        await Assertions.Expect(s.Page.Locator("#custom-url")).ToHaveValueAsync(Feeds.Unfiltered("sidestore"));

        // /install: that section is first and marked as the user's.
        await s.GotoAsync("/install");
        var firstSection = s.Page.Locator("section.installer-card[data-installer]").First;
        Assert.Equal("install-sidestore", await firstSection.GetAttributeAsync("id"));
        await Assertions.Expect(firstSection).ToHaveClassAsync(new Regex(@"(^|\s)is-preferred(\s|$)"));
        Assert.Equal(1, await s.Page.Locator("section.installer-card.is-preferred").CountAsync());
        await Assertions.Expect(firstSection.Locator(".ins-yours")).ToBeVisibleAsync();
        await Assertions.Expect(s.Page.Locator("#your-installer-note")).ToBeVisibleAsync();

        // /app/{id}: the source rows offer the same installer (directly, or first in the dialog).
        var apps = (await s.ApiGetAsync("/apps?limit=1")).Body.GetProperty("items");
        if (apps.GetArrayLength() > 0)
        {
            await s.GotoAsync("/app/" + apps[0].GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture));
            var appQuick = s.Page.Locator("#provenance li[data-source-id] .feed-quick").First;
            await Assertions.Expect(appQuick).ToBeVisibleAsync();
            if (await appQuick.Locator("a[data-feed-add]").CountAsync() > 0)
            {
                Assert.StartsWith("Add to SideStore", Normalize(await appQuick.Locator("a[data-feed-add]").InnerTextAsync()), StringComparison.Ordinal);
            }
            else
            {
                await appQuick.Locator("button[data-feed-more]").ClickAsync();
                await Assertions.Expect(s.Page.Locator(".modal.show select[data-feed-installer]")).ToHaveValueAsync("sidestore");
                await Dom.CloseDialogWithEscapeAsync(s.Page);
            }
        }

        // Forgetting it (a local change only: nothing is sent) puts the install page back in its own order.
        await s.GotoAsync("/install");
        await s.Page.Locator("button#forget-installer").ClickAsync();
        Assert.True(await Dom.EventuallyAsync(async () => await StoredAsync(s) is null), "'Forget' left ih-installer in localStorage");
        await Assertions.Expect(s.Page.Locator("section.installer-card.is-preferred")).ToHaveCountAsync(0);

        Problems.AssertNone("remembered installer", await Problems.RuntimeAsync(s));
    }

    /// <summary>The /sources step of the test above on lists where the first row, or every row, is a source a page
    /// has reason to give no direct link (offline, nothing published). The step passes whichever rows the page makes
    /// direct, none included.</summary>
    [LiveTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Remembered_installer_is_offered_on_a_row_or_first_in_a_rows_dialog_with_stubbed_sources_and_feed(bool everySourceOfflineWithoutApps)
    {
        await using var s = await browser.OpenAsync();
        await OfflineFirstCatalog(everySourceOfflineWithoutApps).InstallAsync(s);
        await s.GotoAsync("/sources");
        Assert.Equal(StubbedRows, await s.Page.Locator(SourcesPage.Rows).CountAsync());
        await s.Page.EvaluateAsync("k => window.localStorage.setItem(k, 'sidestore')", StorageKey);

        await s.GotoAsync("/sources");
        Assert.Equal(StubbedRows, await s.Page.Locator(SourcesPage.Rows).CountAsync());
        var direct = await AssertOfferedOnSourceRowsAsync(s, InstallerInfo.Get("sidestore"));
        // Every row has its action, whatever it is: a direct link never replaces the way into the dialog.
        Assert.Equal(StubbedRows, await s.Page.Locator(SourcesPage.Rows + " .feed-quick button[data-feed-more]").CountAsync());
        Assert.InRange(await s.Page.Locator(SourcesPage.Rows + " .feed-quick a[data-feed-add]").CountAsync(), direct ? 1 : 0, direct ? StubbedRows : 0);
        Assert.Equal("sidestore", await StoredAsync(s));
        Problems.AssertNone("/sources remembered installer (stubbed sources)", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Row_add_link_points_at_that_rows_own_feed_for_the_remembered_installer_browser_check_only()
    {
        await using var s = await browser.OpenAsync();
        if (await OpenSourceAsync(s) is null) return;
        await s.Page.EvaluateAsync("k => window.localStorage.setItem(k, 'livecontainer')", StorageKey);

        await s.GotoAsync("/sources");
        var rows = s.Page.Locator(SourcesPage.Rows).Filter(new LocatorFilterOptions { Has = s.Page.Locator(".feed-quick a[data-feed-add]") });
        var count = Math.Min(3, await rows.CountAsync());
        Assert.True(count > 0, "No row of /sources offers a direct add link although LiveContainer is remembered");
        for (var i = 0; i < count; i++)
        {
            var id = long.Parse(await rows.Nth(i).GetAttributeAsync("data-source-id") ?? "", CultureInfo.InvariantCulture);
            var url = Feeds.OfSources("livecontainer", id);
            Assert.Equal("livecontainer://source?url=" + await s.Page.EvaluateAsync<string>("u => encodeURIComponent(u)", url),
                await rows.Nth(i).Locator(".feed-quick a[data-feed-add]").GetAttributeAsync("href"));
        }
        // Read, never clicked: the stored choice is what it was.
        Assert.Equal("livecontainer", await StoredAsync(s));
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Installer_parameter_wins_on_builder_and_install_without_changing_the_stored_choice()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/install");
        await s.Page.EvaluateAsync("k => window.localStorage.setItem(k, 'sidestore')", StorageKey);

        await s.GotoAsync("/builder?installer=altstore");
        await Assertions.Expect(s.Page.Locator("#b-installer")).ToHaveValueAsync("altstore");
        await Assertions.Expect(s.Page.Locator("#custom-url")).ToHaveValueAsync(Feeds.Unfiltered("altstore"));
        Assert.Equal("sidestore", await StoredAsync(s));
        // Toggling an option on that page does not store the URL's installer either.
        await s.Page.Locator("#b-verified").CheckAsync();
        await Assertions.Expect(s.Page.Locator("#custom-url")).ToHaveValueAsync(new Regex("verified=true"));
        Assert.Equal("sidestore", await StoredAsync(s));

        await s.GotoAsync("/install?installer=feather");
        Assert.Equal("install-feather", await s.Page.Locator("section.installer-card[data-installer]").First.GetAttributeAsync("id"));
        Assert.Equal("sidestore", await StoredAsync(s));

        Problems.AssertNone("?installer= precedence", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Stored_value_that_is_not_an_installer_key_is_ignored_and_removed()
    {
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/install");
        await s.Page.EvaluateAsync("k => window.localStorage.setItem(k, 'SideStore!')", StorageKey);

        await s.GotoAsync("/builder");
        Assert.True(await s.Page.EvaluateAsync<bool>("() => window.IPAHub.ui.installers.preferred() === null"), "An unknown stored value was treated as an installer");
        Assert.Null(await StoredAsync(s));
        Assert.Contains(await s.Page.Locator("#b-installer").InputValueAsync(), InstallerInfo.All.Select(i => i.Key));
        await s.GotoAsync("/install");
        await Assertions.Expect(s.Page.Locator("section.installer-card.is-preferred")).ToHaveCountAsync(0);
        Problems.AssertNone("unknown stored installer", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Pages_work_without_errors_when_local_storage_throws()
    {
        await using var s = await browser.OpenAsync(new SessionOptions { InitScripts = [InitScripts.LocalStorageThrows] });
        var source = await LiveData.SourceWithAppsAsync(s);
        var apps = (await s.ApiGetAsync("/apps?limit=1")).Body.GetProperty("items");
        var pages = new List<string> { "/sources", "/builder", "/install" };
        if (source is not null) pages.Add("/source/" + source.Id.ToString(CultureInfo.InvariantCulture));
        if (apps.GetArrayLength() > 0) pages.Add("/app/" + apps[0].GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture));

        var problems = new List<string>();
        foreach (var path in pages)
        {
            var response = await s.GotoAsync(path);
            if (response.Status != 200) problems.Add($"{path}: HTTP {response.Status}");
            // The probe really is in force, and the page treats it as "nothing remembered".
            if (!await s.Page.EvaluateAsync<bool>("() => { try { window.localStorage.getItem('x'); return false; } catch (e) { return true; } }"))
                problems.Add($"{path}: localStorage did not throw (the test's init script is not in force)");
            if (!await s.Page.EvaluateAsync<bool>("() => window.IPAHub.ui.installers.preferred() === null"))
                problems.Add($"{path}: ui.installers.preferred() is not null without storage");
            if (await s.Page.EvaluateAsync<bool>("() => window.IPAHub.ui.installers.remember('sidestore') !== false"))
                problems.Add($"{path}: ui.installers.remember() did not report the failed write");
        }

        // Choosing an installer still works for the page that is open; it just is not remembered.
        if (source is not null)
        {
            await s.GotoAsync("/source/" + source.Id.ToString(CultureInfo.InvariantCulture));
            var panel = s.Page.Locator(Panel);
            await panel.Locator("select[data-feed-installer]").SelectOptionAsync("livecontainer");
            await Assertions.Expect(panel.Locator("input[data-feed-url]")).ToHaveValueAsync(Feeds.OfSources("livecontainer", source.Id));
            Assert.Equal(1, await panel.Locator("a[data-feed-add]").CountAsync());
            await s.Page.ReloadAsync(new PageReloadOptions { WaitUntil = WaitUntilState.NetworkIdle });
            await s.SettleAsync();
            Assert.NotEqual("", await s.Page.Locator(Panel).Locator("select[data-feed-installer]").InputValueAsync());
        }
        problems.AddRange(await Problems.RuntimeAsync(s));
        Problems.AssertNone("pages without localStorage", problems);
    }

    [LiveFact]
    public async Task Feed_count_is_the_x_entries_header_of_the_shown_feed_url()
    {
        // The one test of this class that talks to the real /custom endpoint: one HEAD by the page, one by the test.
        await using var s = await browser.OpenAsync(new SessionOptions { RealFeeds = true });
        if (await OpenSourceAsync(s) is null) return;
        var panel = s.Page.Locator(Panel);
        var url = await panel.Locator("input[data-feed-url]").InputValueAsync();
        Assert.Matches("^" + Regex.Escape(LiveSite.Origin) + "/custom/[a-z]+" + Feeds.PathFormPattern, url);

        var count = panel.Locator("[data-feed-count]");
        Assert.True(await Dom.EventuallyAsync(async () => !Normalize(await count.InnerTextAsync()).StartsWith("Checking", StringComparison.Ordinal), 20_000),
            "The feed count still reads 'Checking this feed…'");
        var shown = Dom.PlainNumbers(Normalize(await count.InnerTextAsync()));

        var head = await s.FeedHeadAsync(url);
        if (head.Status == 503)
        {
            Assert.Equal("No catalog has been published yet.", shown);
            return;
        }
        Assert.True(head.Status == 200, $"HEAD {url} -> {head.Status}");
        Assert.True(head.Headers.TryGetValue("x-entries", out var header), $"HEAD {url} has no X-Entries header");
        var entries = int.Parse(header!, CultureInfo.InvariantCulture);
        if (entries == 0)
            Assert.Equal("This feed is currently empty. Some installers reject an empty feed." + SourceFeedEmptyNote, shown);
        else
            Assert.Matches($@"^This feed contains {entries} app entr(y|ies)\.$", shown);
        Assert.Contains("X-Entries", head.Headers.TryGetValue("access-control-expose-headers", out var exposed) ? exposed : "", StringComparison.OrdinalIgnoreCase);
        Problems.AssertNone("/source real feed count", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Stubbed_feed_with_five_entries_shows_that_count_and_checks_again_after_an_installer_change()
    {
        await using var s = await browser.OpenAsync();
        await s.StubFeedsAsync(request => StubAnswer.Feed(request.Url.Contains("/custom/esign/", StringComparison.Ordinal) ? 1234 : 5));
        if (await OpenSourceAsync(s) is null) return;
        var panel = s.Page.Locator(Panel);
        await Assertions.Expect(panel.Locator("[data-feed-count]")).ToHaveTextAsync("This feed contains 5 app entries.");

        await panel.Locator("select[data-feed-installer]").SelectOptionAsync("esign");
        await Assertions.Expect(panel.Locator("[data-feed-count]")).ToHaveTextAsync(new Regex(@"^This feed contains 1,?234 app entries\.$"));
        // One HEAD per shown URL: the page does not download the feed to count it.
        var feedRequests = s.Requests.Where(r => r.Url.AbsolutePath.StartsWith("/custom/", StringComparison.Ordinal)).ToList();
        Assert.All(feedRequests, r => Assert.Equal("HEAD", r.Method));
        Assert.Equal(2, feedRequests.Count);
    }

    [LiveFact]
    public async Task Stubbed_empty_feed_is_said_to_be_empty()
    {
        await using var s = await browser.OpenAsync();
        await s.StubFeedsAsync(_ => StubAnswer.Feed(0));
        if (await OpenSourceAsync(s) is null) return;
        var panel = s.Page.Locator(Panel);
        await Assertions.Expect(panel.Locator("[data-feed-count]")).ToHaveTextAsync("This feed is currently empty. Some installers reject an empty feed." + SourceFeedEmptyNote);
        // Still addable: the choice is the user's.
        await Assertions.Expect(panel.Locator("button[data-feed-copy]")).ToBeEnabledAsync();
        Problems.AssertNone("/source stubbed empty feed", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Stubbed_429_says_the_feed_could_not_be_checked_and_keeps_add_and_copy_usable()
    {
        await using var s = await browser.OpenAsync();
        await s.StubFeedsAsync(_ => StubAnswer.Problem(429, "Too many requests"));
        if (await OpenSourceAsync(s) is not { } source) return;
        var panel = s.Page.Locator(Panel);
        await panel.Locator("select[data-feed-installer]").SelectOptionAsync("sidestore");
        await Assertions.Expect(panel.Locator("[data-feed-count]")).ToHaveTextAsync("Could not check this feed right now.");

        // The check failing changes nothing else: the URL, the add link and Copy are there.
        var url = Feeds.OfSources("sidestore", source.Id);
        await Assertions.Expect(panel.Locator("input[data-feed-url]")).ToHaveValueAsync(url);
        await Assertions.Expect(panel.Locator("a[data-feed-add]")).ToBeVisibleAsync();
        Assert.NotNull(await panel.Locator("a[data-feed-add]").GetAttributeAsync("href"));
        Assert.Null(await panel.Locator("a[data-feed-add]").GetAttributeAsync("aria-disabled"));
        await Assertions.Expect(panel.Locator("button[data-feed-copy]")).ToBeEnabledAsync();
        // Chromium logs the stubbed 429 as a console error, so the console is not asserted here.
        Assert.Empty(s.PageErrors);
        Assert.Empty(await s.UnhandledRejectionsAsync());
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Stubbed_503_before_the_first_publication_says_no_catalog_has_been_published()
    {
        await using var s = await browser.OpenAsync();
        await s.StubFeedsAsync(_ => StubAnswer.Problem(503, "No publication yet", "The first catalog has not been published."));
        if (await OpenSourceAsync(s) is null) return;
        await Assertions.Expect(s.Page.Locator(Panel).Locator("[data-feed-count]")).ToHaveTextAsync("No catalog has been published yet.");
        Assert.Empty(s.PageErrors);
        Assert.Empty(await s.UnhandledRejectionsAsync());
        Assert.Empty(s.BlockedWrites);
    }

    [LiveFact]
    public async Task Row_dialog_is_one_tap_away_says_what_it_adds_and_returns_focus_to_its_button_with_stubbed_feed()
    {
        // The rows are the live site's; the feed behind the dialog is the session's default stub (X-Entries: 3).
        await using var s = await browser.OpenAsync();
        await s.GotoAsync("/sources");
        if (await s.Page.Locator(SourcesPage.Rows).CountAsync() == 0)
        {
            await LiveData.AssertEmptyDirectoryAsync(s);
            return;
        }
        await AssertRowDialogAsync(s);
    }

    /// <summary>The same steps on lists where the first row, or every row, is a source a page has reason to give no
    /// direct link (offline, nothing published): the steps pass whether the row they use turns into a direct link
    /// after an installer is chosen or keeps its "Add feed" button.</summary>
    [LiveTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Row_dialog_works_whichever_rows_get_a_direct_link_with_stubbed_sources_and_feed(bool everySourceOfflineWithoutApps)
    {
        await using var s = await browser.OpenAsync();
        await OfflineFirstCatalog(everySourceOfflineWithoutApps).InstallAsync(s);
        await s.GotoAsync("/sources");
        Assert.Equal(StubbedRows, await s.Page.Locator(SourcesPage.Rows).CountAsync());
        await AssertRowDialogAsync(s);
    }

    /* ---------- shared steps ---------- */

    /// <summary>
    /// /sources is open with rows and an installer with a scheme is remembered (criteria 12 and 15). The row is found
    /// by what it shows: a row with a direct link reads "Add to {Label}" with "More" beside it, and the page's one
    /// fallback note is visible. When the page gives no row a direct link, the installer is the selected one in the
    /// first row's dialog. Returns whether a direct link was found.
    /// </summary>
    private static async Task<bool> AssertOfferedOnSourceRowsAsync(PageSession s, InstallerInfo installer)
    {
        var quicks = s.Page.Locator(SourcesPage.Rows + " .feed-quick");
        await Assertions.Expect(quicks.First).ToBeVisibleAsync();
        // One note for the whole page stands in for a fallback line per row.
        var note = s.Page.Locator("p#add-note");
        Assert.Equal(1, await note.CountAsync());

        var direct = quicks.Filter(new LocatorFilterOptions { Has = s.Page.Locator("a[data-feed-add]") });
        if (await direct.CountAsync() > 0)
        {
            var quick = direct.First;
            Assert.StartsWith("Add to " + installer.Label, Normalize(await quick.Locator("a[data-feed-add]").InnerTextAsync()), StringComparison.Ordinal);
            Assert.StartsWith("More", Normalize(await quick.Locator("button[data-feed-more]").InnerTextAsync()), StringComparison.Ordinal);
            await Assertions.Expect(note).ToBeVisibleAsync();
            Assert.NotEqual("", Normalize(await note.InnerTextAsync()));
            return true;
        }

        var open = quicks.First.Locator("button[data-feed-more]");
        Assert.StartsWith("Add feed", Normalize(await open.InnerTextAsync()), StringComparison.Ordinal);
        await open.ClickAsync();
        await Assertions.Expect(s.Page.Locator(".modal.show select[data-feed-installer]")).ToHaveValueAsync(installer.Key);
        await Dom.CloseDialogWithEscapeAsync(s.Page);
        return false;
    }

    /// <summary>
    /// /sources is open with rows and no installer is remembered: every row has one "Add feed" button, the dialog
    /// behind it says what it adds and returns focus to that button, and an installer chosen in the dialog is
    /// remembered. After that the row shows either the direct link with "More" beside it or, where the page gives it
    /// no direct link, its "Add feed" button as before.
    /// </summary>
    private static async Task AssertRowDialogAsync(PageSession s)
    {
        // Nothing remembered: one button per row, no direct link anywhere.
        var directLinks = s.Page.Locator(SourcesPage.Rows + " .feed-quick a[data-feed-add]");
        Assert.Equal(0, await directLinks.CountAsync());
        var row = await RowForActionAsync(s);
        var id = long.Parse(await row.GetAttributeAsync("data-source-id") ?? "", CultureInfo.InvariantCulture);
        var name = Normalize(await row.Locator(".source-card-title a").InnerTextAsync());
        var quick = row.Locator(".feed-quick");
        var open = quick.Locator("button[data-feed-more]");
        Assert.StartsWith("Add feed", Normalize(await open.InnerTextAsync()), StringComparison.Ordinal);
        // Its accessible name says which source it is for.
        Assert.Contains(name, Normalize(await open.EvaluateAsync<string>("b => b.textContent")), StringComparison.Ordinal);

        await open.ClickAsync();
        var dialog = s.Page.Locator(".modal.show");
        await Assertions.Expect(dialog).ToBeVisibleAsync();
        var panel = dialog.Locator(".feed-panel");
        var scope = Normalize(await panel.Locator(".feed-scope").InnerTextAsync());
        Assert.StartsWith("Adds a feed with ", scope, StringComparison.Ordinal);
        Assert.EndsWith(" to your installer. It does not install an app.", scope, StringComparison.Ordinal);
        Assert.Contains(name, scope, StringComparison.Ordinal);
        Assert.Equal(InstallerInfo.All.Select(i => i.Key), await panel.Locator("select[data-feed-installer] option").EvaluateAllAsync<string[]>("os => os.map(o => o.value)"));
        var installer = await panel.Locator("select[data-feed-installer]").InputValueAsync();
        await Assertions.Expect(panel.Locator("input[data-feed-url]")).ToHaveValueAsync(Feeds.OfSources(installer, id));
        Assert.Contains("has not been tested on an iPhone", Normalize(await panel.InnerTextAsync()), StringComparison.Ordinal);
        // Stubbed data: 3 is the X-Entries of the session's default feed stub, not a count of the live feed (the
        // live count is compared in Feed_count_is_the_x_entries_header_of_the_shown_feed_url).
        await Assertions.Expect(panel.Locator("[data-feed-count]")).ToHaveTextAsync("This feed contains 3 app entries.");
        Assert.Equal("true", await dialog.GetAttributeAsync("aria-modal"));
        // Next to the add link, what to do when nothing opens (ESign and Scarlet have no link and say so instead).
        if (InstallerInfo.Get(installer).HasAddLink)
        {
            Assert.Equal(1, await panel.Locator("a[data-feed-add]").CountAsync());
            Assert.Contains($"Nothing opened? Copy the URL and add it in {InstallerInfo.Get(installer).Label}.",
                Normalize(await panel.Locator(".feed-help").InnerTextAsync()), StringComparison.Ordinal);
        }

        // Escape closes it and focus is back on the button that opened it.
        await Dom.CloseDialogWithEscapeAsync(s.Page);
        Assert.True(await Dom.EventuallyAsync(() => open.EvaluateAsync<bool>("b => document.activeElement === b")),
            $"After closing the dialog focus is on {await Dom.ActiveElementAsync(s.Page)}, expected the row's 'Add feed' button");

        // Choosing an installer in the dialog remembers it.
        await open.ClickAsync();
        await s.Page.Locator(".modal.show select[data-feed-installer]").SelectOptionAsync("altstore");
        await Assertions.Expect(s.Page.Locator(".modal.show input[data-feed-url]")).ToHaveValueAsync(Feeds.OfSources("altstore", id));
        await Assertions.Expect(s.Page.Locator(".modal.show .feed-help")).ToContainTextAsync("Nothing opened? Copy the URL and add it in AltStore.");
        Assert.EndsWith("/install#install-altstore", await s.Page.Locator(".modal.show .feed-help a").First.GetAttributeAsync("href") ?? "", StringComparison.Ordinal);
        Assert.True(await Dom.EventuallyAsync(async () => await StoredAsync(s) == "altstore"), "Choosing AltStore in the dialog did not store ih-installer=altstore");
        await Dom.CloseDialogWithEscapeAsync(s.Page);

        // The row follows the choice: the direct link with "More" beside it, or (a row the page gives no direct
        // link) the one "Add feed" button it had. Either way the dialog stays one tap away.
        await Assertions.Expect(open).ToBeVisibleAsync();
        var link = quick.Locator("a[data-feed-add]");
        if (await link.CountAsync() > 0)
        {
            Assert.Equal(1, await link.CountAsync());
            await Assertions.Expect(link).ToHaveTextAsync(new Regex("^Add to AltStore"));
            await Assertions.Expect(open).ToHaveTextAsync(new Regex("^More"));
        }
        else
        {
            await Assertions.Expect(open).ToHaveTextAsync(new Regex("^Add feed"));
        }
        // Every direct link on the page is for the chosen installer, and with one on the page its one fallback note
        // is there to read.
        var labels = await directLinks.AllInnerTextsAsync();
        Assert.All(labels, label => Assert.StartsWith("Add to AltStore", Normalize(label), StringComparison.Ordinal));
        var note = s.Page.Locator("p#add-note");
        Assert.Equal(1, await note.CountAsync());
        if (labels.Count > 0) await Assertions.Expect(note).ToBeVisibleAsync();

        Problems.AssertNone("/sources feed dialog", await Problems.RuntimeAsync(s));
    }

    /* ---------- helpers ---------- */

    /// <summary>Opens the page of a live source that lists published apps and waits for its feed block. On a catalog
    /// without sources it asserts the honest empty directory and returns null.</summary>
    private static async Task<LiveData.LiveSource?> OpenSourceAsync(PageSession s)
    {
        var source = await LiveData.SourceWithAppsAsync(s);
        if (source is null)
        {
            await LiveData.AssertEmptyDirectoryAsync(s);
            return null;
        }
        await s.GotoAsync("/source/" + source.Id.ToString(CultureInfo.InvariantCulture));
        await Assertions.Expect(s.Page.Locator(Panel)).ToBeVisibleAsync();
        return source;
    }

    private const int StubbedRows = 4;

    /// <summary>Four stubbed sources: the first is offline and its published app count is not known; with
    /// <paramref name="everySource"/> all four are offline and list no published app.</summary>
    private static StubCatalog OfflineFirstCatalog(bool everySource)
    {
        var catalog = StubCatalog.Ordinary(StubbedRows).WithStatus(0, "Offline").WithPublishedApps(0, null);
        if (!everySource) return catalog;
        for (var i = 0; i < StubbedRows; i++) catalog.WithStatus(i, "Offline").WithPublishedApps(i, 0);
        return catalog;
    }

    /// <summary>
    /// The row of the open /sources list to try the row action on: the first whose item in the page's own /sources
    /// answer lists published apps and is not offline, else the first row. The data only chooses a row that is likely
    /// to get a direct link, so the live run usually sees that outcome; what the row must show is never derived from it.
    /// </summary>
    private static async Task<ILocator> RowForActionAsync(PageSession s)
    {
        var answer = await s.ApiResponseAsync("/sources") ?? throw new Xunit.Sdk.XunitException("/sources did not load /api/v1/sources.");
        foreach (var item in answer.GetProperty("items").EnumerateArray())
        {
            var apps = item.TryGetProperty("publishedAppCount", out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : 0;
            var status = item.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
            if (apps <= 0 || status == "Offline") continue;
            var row = s.Page.Locator($"{SourcesPage.Rows}[data-source-id=\"{item.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture)}\"]");
            if (await row.CountAsync() == 1) return row;
        }
        return s.Page.Locator(SourcesPage.Rows).First;
    }

    private static Task<string?> StoredAsync(PageSession s) => s.Page.EvaluateAsync<string?>("k => window.localStorage.getItem(k)", StorageKey);

    private static string Normalize(string text) => Regex.Replace(text, @"\s+", " ").Trim();
}
