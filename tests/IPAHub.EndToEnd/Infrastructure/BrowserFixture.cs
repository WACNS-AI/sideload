using Microsoft.Playwright;

namespace IPAHub.EndToEnd.Infrastructure;

/// <summary>
/// One headless Chromium for the whole run. All tests share one collection, so they run one after another: the suite
/// is polite to a live site (one page at a time, a few dozen page loads in total).
/// </summary>
public sealed class BrowserFixture : IAsyncLifetime
{
    private IPlaywright? _playwright;
    private IBrowser? _browser;

    public IBrowser Browser => _browser ?? throw new InvalidOperationException(LiveSite.SkipReason);

    public async Task InitializeAsync()
    {
        // xUnit builds collection fixtures even when every test is skipped: never start a browser then.
        if (!LiveSite.Configured) return;
        _playwright = await Playwright.CreateAsync();
        _browser = await _playwright.Chromium.LaunchAsync(new BrowserTypeLaunchOptions { Headless = true });
    }

    public async Task DisposeAsync()
    {
        if (_browser is not null) await _browser.DisposeAsync();
        _playwright?.Dispose();
    }

    /// <summary>Opens a fresh, isolated browser context (empty storage) with the read-only guard and diagnostics.</summary>
    public Task<PageSession> OpenAsync(ColorScheme colorScheme = ColorScheme.Light) => PageSession.OpenAsync(Browser, colorScheme);
}

[CollectionDefinition(Name)]
public sealed class LiveSiteCollection : ICollectionFixture<BrowserFixture>
{
    public const string Name = "Live site";
}
