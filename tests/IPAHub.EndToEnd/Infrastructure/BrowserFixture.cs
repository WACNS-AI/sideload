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

    /// <summary>Opens a fresh, isolated browser context (empty storage) with the read-only guard and diagnostics:
    /// 1280 x 900, no permissions, /custom feeds stubbed.</summary>
    public Task<PageSession> OpenAsync(ColorScheme colorScheme = ColorScheme.Light) =>
        PageSession.OpenAsync(Browser, new SessionOptions { ColorScheme = colorScheme });

    /// <summary>The same, with a given viewport and, optionally, granted permissions (for example
    /// <c>clipboard-read</c>, <c>clipboard-write</c>) and scripts that run before every page's own scripts.</summary>
    public Task<PageSession> OpenAsync(int width, int height, ColorScheme colorScheme = ColorScheme.Light,
        IEnumerable<string>? permissions = null, IEnumerable<string>? initScripts = null, bool realFeeds = false) =>
        PageSession.OpenAsync(Browser, new SessionOptions
        {
            Width = width,
            Height = height,
            ColorScheme = colorScheme,
            Permissions = permissions?.ToList() ?? [],
            InitScripts = initScripts?.ToList() ?? [],
            RealFeeds = realFeeds,
        });

    public Task<PageSession> OpenAsync(SessionOptions options) => PageSession.OpenAsync(Browser, options);
}

/// <summary>How a <see cref="PageSession"/>'s browser context is set up. The default is the desktop context the
/// suite has always used (1280 x 900, light, no permissions).</summary>
public sealed record SessionOptions
{
    public int Width { get; init; } = 1280;
    public int Height { get; init; } = 900;
    public ColorScheme ColorScheme { get; init; } = ColorScheme.Light;
    /// <summary>Permissions granted to the site under test, for example <c>clipboard-read</c> and <c>clipboard-write</c>.</summary>
    public IReadOnlyList<string> Permissions { get; init; } = [];
    /// <summary>Scripts evaluated in every document before the page's own scripts (see <see cref="InitScripts"/>).</summary>
    public IReadOnlyList<string> InitScripts { get; init; } = [];
    /// <summary>
    /// False (the default): GET and HEAD of /custom/** are answered by a stub, because the real endpoint allows 30
    /// requests a minute per network and every page-side feed check is one HEAD. True only in a test that asserts a
    /// real feed answer; its requests draw from <see cref="FeedBudget"/>.
    /// </summary>
    public bool RealFeeds { get; init; }
}

[CollectionDefinition(Name)]
public sealed class LiveSiteCollection : ICollectionFixture<BrowserFixture>
{
    public const string Name = "Live site";
}
