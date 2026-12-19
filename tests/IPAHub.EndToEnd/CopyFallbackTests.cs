using System.Globalization;
using IPAHub.EndToEnd.Infrastructure;
using Microsoft.Playwright;

namespace IPAHub.EndToEnd;

/// <summary>
/// Copying a feed URL (contract 4.3; section 8, criteria 18 to 20): it succeeds through the Clipboard API or the legacy
/// path and says so visibly and to screen readers; when both fail, an error appears, the URL field is focused with its
/// whole text selected (so it can be copied by hand) and nothing is thrown. Copying is local to the browser: no
/// request is sent. Feeds are stubbed. On a catalog without sources the source-page tests assert the honest empty
/// directory instead; the builder and install tests need no catalog.
/// </summary>
[Collection(LiveSiteCollection.Name)]
public sealed class CopyFallbackTests(BrowserFixture browser)
{
    private const string FeedField = "#source-feed .feed-panel input[data-feed-url]";
    private const string FeedCopy = "#source-feed .feed-panel button[data-feed-copy]";
    private const string Failure = "Copy failed. Select the text and copy it manually.";
    private static readonly string[] Clipboard = ["clipboard-read", "clipboard-write"];

    [LiveFact]
    public async Task Copy_puts_the_feed_url_on_the_clipboard_and_confirms_it_visibly_and_to_screen_readers()
    {
        await using var s = await browser.OpenAsync(1280, 900, permissions: Clipboard);
        if (!await OpenSourceAsync(s)) return;
        var url = await s.Page.Locator(FeedField).InputValueAsync();
        Assert.StartsWith(LiveSite.Origin + "/custom/", url, StringComparison.Ordinal);

        await s.Page.Locator(FeedCopy).ClickAsync();

        await AssertToastAsync(s, "Copied");
        // A plain-http test site is not a secure context: it has no Clipboard API to read back from, and the copy
        // went through the legacy path.
        if (await s.Page.EvaluateAsync<bool>("() => window.isSecureContext && !!navigator.clipboard"))
            Assert.Equal(url, await s.Page.EvaluateAsync<string>("() => navigator.clipboard.readText()"));
        Problems.AssertNone("copy with the Clipboard API", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Copy_succeeds_through_the_legacy_path_when_there_is_no_clipboard_api()
    {
        await using var s = await browser.OpenAsync(new SessionOptions { InitScripts = [InitScripts.CopyThroughLegacyPathOnly] });
        if (!await OpenSourceAsync(s)) return;
        var url = await s.Page.Locator(FeedField).InputValueAsync();

        await s.Page.Locator(FeedCopy).ClickAsync();

        await AssertToastAsync(s, "Copied");
        // What document.execCommand('copy') was asked to copy is the URL, all of it.
        Assert.Equal(url, await s.Page.EvaluateAsync<string?>("() => window.__e2eCopied"));
        Problems.AssertNone("copy through the legacy path", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task When_both_copy_paths_fail_an_error_shows_and_the_url_field_is_focused_with_its_whole_value_selected()
    {
        await using var s = await browser.OpenAsync(new SessionOptions { InitScripts = [InitScripts.CopyAlwaysFails] });
        if (!await OpenSourceAsync(s)) return;
        var url = await s.Page.Locator(FeedField).InputValueAsync();

        await s.Page.Locator(FeedCopy).ClickAsync();

        await AssertFailureAsync(s, FeedField, url);
        // Nothing was thrown and no promise was left rejected.
        Problems.AssertNone("copy failure", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Builder_bar_copy_failure_focuses_the_url_field_with_its_whole_value_selected_at_390px()
    {
        await using var s = await browser.OpenAsync(390, 844, initScripts: [InitScripts.CopyAlwaysFails]);
        await s.GotoAsync("/builder?installer=sidestore");
        var url = await s.Page.Locator("input#custom-url").InputValueAsync();
        Assert.Equal(Feeds.Unfiltered("sidestore"), url);
        await Assertions.Expect(s.Page.Locator("#builder-bar")).ToBeVisibleAsync();

        await s.Page.Locator("#builder-bar button#bar-copy").ClickAsync();

        await AssertFailureAsync(s, "input#custom-url", url);
        // The focused field is on screen and not underneath the sticky bar or the bottom navigation.
        var covered = await s.Page.EvaluateAsync<string?>("""
            () => {
              const field = document.querySelector('input#custom-url').getBoundingClientRect();
              const under = selector => {
                const el = document.querySelector(selector);
                if (!el) return false;
                const r = el.getBoundingClientRect();
                return r.height > 0 && field.bottom > r.top + 1 && field.top < r.bottom - 1;
              };
              if (field.top < 0 || field.bottom > window.innerHeight) return 'outside the viewport (' + Math.round(field.top) + ' to ' + Math.round(field.bottom) + ')';
              if (under('#builder-bar')) return 'under #builder-bar';
              if (under('.bottom-nav')) return 'under the bottom navigation';
              return null;
            }
            """);
        Assert.True(covered is null, "After a failed copy the URL field is " + covered);
        Problems.AssertNone("builder bar copy failure", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Builder_bar_copy_puts_the_feed_url_on_the_clipboard_at_390px()
    {
        await using var s = await browser.OpenAsync(390, 844, permissions: Clipboard);
        await s.GotoAsync("/builder?installer=sidestore&limit=25");
        var url = await s.Page.Locator("input#custom-url").InputValueAsync();
        Assert.Equal(LiveSite.Origin + "/custom/sidestore/limit=25.json", url);

        await s.Page.Locator("#builder-bar button#bar-copy").ClickAsync();

        await AssertToastAsync(s, "Copied");
        if (await s.Page.EvaluateAsync<bool>("() => window.isSecureContext && !!navigator.clipboard"))
            Assert.Equal(url, await s.Page.EvaluateAsync<string>("() => navigator.clipboard.readText()"));
        Problems.AssertNone("builder bar copy", await Problems.RuntimeAsync(s));
    }

    [LiveFact]
    public async Task Copy_field_button_reads_copied_for_a_moment_and_on_failure_selects_its_field()
    {
        // ui.copyField, as /install uses it for each published repository URL.
        const string field = "#install-sidestore .repo-url-slot input";
        const string button = "#install-sidestore .repo-url-slot .input-group button";
        await using (var s = await browser.OpenAsync(1280, 900, permissions: Clipboard))
        {
            await s.GotoAsync("/install");
            if (await s.Page.Locator(field).CountAsync() == 0)
            {
                // Before the first publication there is no repository URL to copy, and the page says so.
                Assert.Contains("No repository has been published yet", await s.Page.Locator("#install-sidestore .repo-url-slot").InnerTextAsync(), StringComparison.Ordinal);
                return;
            }
            var url = await s.Page.Locator(field).InputValueAsync();
            await Assertions.Expect(s.Page.Locator(button)).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^\\s*Copy\\b(?!ied)"));
            await s.Page.Locator(button).ClickAsync();
            await Assertions.Expect(s.Page.Locator(button)).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^\\s*Copied"));
            if (await s.Page.EvaluateAsync<bool>("() => window.isSecureContext && !!navigator.clipboard"))
                Assert.Equal(url, await s.Page.EvaluateAsync<string>("() => navigator.clipboard.readText()"));
            // ...and goes back to "Copy" (after two seconds).
            await Assertions.Expect(s.Page.Locator(button)).ToHaveTextAsync(new System.Text.RegularExpressions.Regex("^\\s*Copy\\b(?!ied)"),
                new LocatorAssertionsToHaveTextOptions { Timeout = 6_000 });
            Problems.AssertNone("copy field", await Problems.RuntimeAsync(s));
        }

        await using (var s = await browser.OpenAsync(new SessionOptions { InitScripts = [InitScripts.CopyAlwaysFails] }))
        {
            await s.GotoAsync("/install");
            var url = await s.Page.Locator(field).InputValueAsync();
            await s.Page.Locator(button).ClickAsync();
            await AssertFailureAsync(s, field, url);
            Problems.AssertNone("copy field failure", await Problems.RuntimeAsync(s));
        }
    }

    /* ---------- helpers ---------- */

    /// <summary>Opens a live source's page and waits for its feed block; false after asserting the honest empty
    /// directory when the catalog has no source.</summary>
    private static async Task<bool> OpenSourceAsync(PageSession s)
    {
        var source = await LiveData.SourceWithAppsAsync(s);
        if (source is null)
        {
            await LiveData.AssertEmptyDirectoryAsync(s);
            return false;
        }
        await s.GotoAsync("/source/" + source.Id.ToString(CultureInfo.InvariantCulture));
        await Assertions.Expect(s.Page.Locator(FeedField)).ToBeVisibleAsync();
        return true;
    }

    /// <summary>A visible toast whose text contains <paramref name="text"/>, inside a live region (so a screen reader
    /// announces it) or repeated in the page's status region.</summary>
    private static async Task AssertToastAsync(PageSession s, string text)
    {
        var toast = s.Page.Locator("#toast-region .ih-toast").Filter(new LocatorFilterOptions { HasText = text });
        await Assertions.Expect(toast.First).ToBeVisibleAsync();
        var announced = await Dom.EventuallyAsync(() => s.Page.EvaluateAsync<bool>("""
            text => {
              const toast = Array.from(document.querySelectorAll('#toast-region .ih-toast')).find(t => t.textContent.includes(text));
              const status = document.getElementById('live-region');
              return (!!toast && !!toast.closest('[aria-live]')) || (!!status && status.textContent.includes(text));
            }
            """, text), 3_000);
        Assert.True(announced, $"'{text}' is shown but not in a live region: a screen reader would not announce it");
    }

    /// <summary>The failure toast and announcement, focus on the field and its whole value selected.</summary>
    private static async Task AssertFailureAsync(PageSession s, string fieldSelector, string value)
    {
        var toast = s.Page.Locator("#toast-region .ih-toast").Filter(new LocatorFilterOptions { HasText = "Copy failed" });
        await Assertions.Expect(toast.First).ToBeVisibleAsync();
        Assert.Contains(Failure, await toast.First.InnerTextAsync(), StringComparison.Ordinal);
        var announced = await Dom.EventuallyAsync(() => s.Page.EvaluateAsync<bool>(
            "() => { const r = document.getElementById('live-region'); return !!r && r.textContent.includes('Copy failed'); }"), 3_000);
        Assert.True(announced, "The copy failure was not announced in #live-region");

        var state = await s.Page.EvaluateAsync<int[]>("""
            selector => {
              const field = document.querySelector(selector);
              return [document.activeElement === field ? 1 : 0, field.selectionStart, field.selectionEnd, field.value.length];
            }
            """, fieldSelector);
        Assert.True(state[0] == 1, $"After a failed copy focus is on {await Dom.ActiveElementAsync(s.Page)}, expected the URL field {fieldSelector}");
        Assert.True(state[1] == 0 && state[2] == value.Length && state[3] == value.Length,
            $"After a failed copy characters {state[1]} to {state[2]} of {state[3]} are selected, expected all {value.Length}");
        Assert.Equal(value, await s.Page.Locator(fieldSelector).InputValueAsync());
        Assert.Empty(s.PageErrors);
        Assert.Empty(await s.UnhandledRejectionsAsync());
    }
}
