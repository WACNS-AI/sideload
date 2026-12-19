using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using IPAHub.Host.Web;
using IPAHub.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;

namespace IPAHub.IntegrationTests.Web;

/// <summary>The public site through the real host: clean URLs, the 404 page, caching, content types and the boundary
/// with machine endpoints (API, health, publication files) that must never be answered with HTML.</summary>
public sealed class WebModuleTests(MySqlFixture db) : IClassFixture<MySqlFixture>
{
    public static readonly string[] CleanUrls =
    [
        "/", "/explore", "/games", "/apps", "/emulators", "/utilities", "/app/1", "/app/9007199254740991", "/sources", "/source/42",
        "/updates", "/builder", "/install", "/status", "/api-docs", "/submit", "/about", "/transparency",
    ];

    private static HttpClient Client(HostFactory f) => f.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    [MySqlFact]
    public async Task Every_clean_url_serves_its_page_as_html()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        foreach (var url in CleanUrls)
        {
            using var res = await client.GetAsync(url);
            Assert.True(res.StatusCode == HttpStatusCode.OK, $"{url} -> {(int)res.StatusCode}");
            Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
            Assert.Equal("utf-8", res.Content.Headers.ContentType?.CharSet);
            var cc = res.Headers.CacheControl;
            Assert.True(cc is { Public: true, MustRevalidate: true, NoTransform: true } && cc.MaxAge <= TimeSpan.FromMinutes(5), $"{url}: html cache {cc}");
            Assert.NotNull(res.Headers.ETag);
            var html = await res.Content.ReadAsStringAsync();
            Assert.Contains("<main id=\"main\"", html, StringComparison.Ordinal);
            Assert.DoesNotContain("Page not found", html, StringComparison.Ordinal);
        }
    }

    [MySqlFact]
    public async Task Each_route_serves_its_own_file()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        Assert.Contains("<title>Explore", await client.GetStringAsync("/explore"), StringComparison.Ordinal);
        Assert.Contains("data-preset-category=\"games\"", await client.GetStringAsync("/games"), StringComparison.Ordinal);
        Assert.Contains("/js/pages/app.js", await client.GetStringAsync("/app/7"), StringComparison.Ordinal);
        Assert.Contains("/js/pages/source.js", await client.GetStringAsync("/source/7"), StringComparison.Ordinal);
        Assert.Contains("/js/pages/home.js", await client.GetStringAsync("/"), StringComparison.Ordinal);
        Assert.Contains("id=\"privacy\"", await client.GetStringAsync("/transparency"), StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Head_and_conditional_requests_work_for_pages()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/explore"));
        Assert.Equal(HttpStatusCode.OK, head.StatusCode);

        using var first = await client.GetAsync("/status");
        var etag = first.Headers.ETag;
        Assert.NotNull(etag);
        using var again = new HttpRequestMessage(HttpMethod.Get, "/status");
        again.Headers.IfNoneMatch.Add(etag);
        using var notModified = await client.SendAsync(again);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
    }

    [MySqlTheory]
    [InlineData("/nope")]
    [InlineData("/nope/deeper/still")]
    [InlineData("/app/not-a-number")]
    [InlineData("/source/")]
    [InlineData("/js/does-not-exist.js")]
    public async Task Unknown_site_paths_get_the_404_page(string url)
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var res = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Page not found", await res.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.True(res.Headers.CacheControl is { NoCache: true, NoTransform: true }, $"{url}: 404 cache {res.Headers.CacheControl}");

        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, url));
        Assert.Equal(HttpStatusCode.NotFound, head.StatusCode);
    }

    [MySqlTheory]
    [InlineData("/api/v1/does-not-exist")]
    [InlineData("/api/nothing")]
    [InlineData("/health/nothing")]
    [InlineData("/repo.not-there.json")]
    [InlineData("/repo.../x.json")]
    [InlineData("/g/abc/repo.json")]
    [InlineData("/custom/nothing")]
    [InlineData("/metrics/nothing")]
    public async Task Machine_paths_are_never_answered_with_html(string url)
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var res = await client.GetAsync(url);
        Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
        Assert.NotEqual("text/html", res.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("<html", await res.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [MySqlFact]
    public async Task Machine_endpoints_still_work_beside_the_site()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/openapi/v1.json")).StatusCode);
        using var repo = await client.GetAsync("/repo.json");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, repo.StatusCode); // no publication yet: the publication endpoint answers, not the site
        Assert.NotEqual("text/html", repo.Content.Headers.ContentType?.MediaType);
    }

    [MySqlFact]
    public async Task Vendored_libraries_and_tokens_are_cached_long_and_own_assets_short()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);

        using var jq = await client.GetAsync("/lib/jquery/jquery.min.js");
        Assert.Equal(HttpStatusCode.OK, jq.StatusCode);
        Assert.Equal("text/javascript", jq.Content.Headers.ContentType?.MediaType);
        Assert.True(jq.Headers.CacheControl?.MaxAge >= TimeSpan.FromDays(7), "lib max-age");
        Assert.True(jq.Headers.CacheControl?.Public);

        using var bs = await client.GetAsync("/lib/bootstrap/bootstrap.min.css");
        Assert.Equal("text/css", bs.Content.Headers.ContentType?.MediaType);
        Assert.True(bs.Headers.CacheControl?.MaxAge >= TimeSpan.FromDays(7));

        using var tokens = await client.GetAsync("/shared/css/tokens.css");
        Assert.Equal(HttpStatusCode.OK, tokens.StatusCode);
        Assert.True(tokens.Headers.CacheControl?.MaxAge >= TimeSpan.FromDays(7));

        // The site's own scripts and stylesheets are checked with the server before every use, with or without the
        // release token the pages put in the query (the static file middleware ignores it): a page never runs a new
        // page script against a ui.js kept from before a deployment.
        foreach (var own in new[] { "/js/api.js", "/js/ui.js", "/js/pages/explore.js", "/css/site.css", "/css/pages/sources.css",
                     "/js/ui.js?v=20261220", "/css/site.css?v=anything" })
        {
            using var res = await client.GetAsync(own);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Equal(TimeSpan.Zero, res.Headers.CacheControl?.MaxAge);
            Assert.True(res.Headers.CacheControl?.MustRevalidate, $"{own} must be revalidated on every load");
            Assert.True(res.Headers.ETag is not null || res.Content.Headers.LastModified is not null, $"{own} has no validator, so it could not be revalidated");
        }

        using var svg = await client.GetAsync("/img/app-fallback.svg");
        Assert.Equal("image/svg+xml", svg.Content.Headers.ContentType?.MediaType);
    }

    [MySqlFact]
    public async Task Every_html_response_forbids_transformation_and_other_responses_are_left_alone()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);

        // Static HTML (the admin UI) keeps its cache policy and gains no-transform, once.
        using var admin = await client.GetAsync(WebPages.AdminIndex);
        Assert.Equal(HttpStatusCode.OK, admin.StatusCode);
        Assert.Equal("text/html", admin.Content.Headers.ContentType?.MediaType);
        Assert.True(admin.Headers.CacheControl is { Public: true, MustRevalidate: true, NoTransform: true }, $"admin html cache {admin.Headers.CacheControl}");
        Assert.Single(admin.Headers.GetValues("Cache-Control").SelectMany(v => v.Split(',')), d => d.Trim() == "no-transform");

        using var page = await client.GetAsync("/");
        Assert.Single(page.Headers.GetValues("Cache-Control").SelectMany(v => v.Split(',')), d => d.Trim() == "no-transform");

        // HEAD carries the same header.
        using var head = await client.SendAsync(new HttpRequestMessage(HttpMethod.Head, "/status"));
        Assert.True(head.Headers.CacheControl?.NoTransform, "HEAD /status");

        // Scripts, styles and JSON are not HTML: their cache headers are not touched.
        using var js = await client.GetAsync("/js/ui.js");
        Assert.False(js.Headers.CacheControl?.NoTransform ?? false, "/js/ui.js");
        using var health = await client.GetAsync("/health/live");
        Assert.False(health.Headers.CacheControl?.NoTransform ?? false, "/health/live");
    }

    /// <summary>no-transform on HTML also stops Cloudflare compressing it, so the origin must send HTML compressed.</summary>
    [MySqlTheory]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task Html_is_compressed_at_the_origin_because_no_transform_stops_edge_compression(string encoding)
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var plain = await client.GetAsync("/");
        var expected = await plain.Content.ReadAsStringAsync();
        Assert.Empty(plain.Content.Headers.ContentEncoding); // no Accept-Encoding: identity

        foreach (var url in new[] { "/", "/explore", "/status", WebPages.AdminIndex, "/nope" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(encoding));
            using var res = await client.SendAsync(req);
            Assert.Equal("text/html", res.Content.Headers.ContentType?.MediaType);
            Assert.True(res.Headers.CacheControl?.NoTransform, $"{url}: no-transform");
            Assert.Equal([encoding], res.Content.Headers.ContentEncoding);
            Assert.Contains("Accept-Encoding", res.Headers.Vary);

            var compressed = await res.Content.ReadAsByteArrayAsync();
            await using var input = new MemoryStream(compressed);
            await using Stream decoder = encoding == "br"
                ? new BrotliStream(input, CompressionMode.Decompress)
                : new GZipStream(input, CompressionMode.Decompress);
            using var reader = new StreamReader(decoder);
            var html = await reader.ReadToEndAsync();
            Assert.Contains("<html", html, StringComparison.OrdinalIgnoreCase);
            Assert.True(compressed.Length < Encoding.UTF8.GetByteCount(html), $"{url}: {compressed.Length} bytes is not smaller");
            if (url == "/") Assert.Equal(expected, html);
        }

        // Not HTML, so no no-transform: Cloudflare still compresses these at the edge and the origin leaves them alone.
        foreach (var url in new[] { "/js/ui.js", "/css/site.css", "/health/live" })
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue(encoding));
            using var res = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            Assert.Empty(res.Content.Headers.ContentEncoding);
        }
    }

    [MySqlFact]
    public async Task Compressed_pages_still_answer_head_and_conditional_requests()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var first = new HttpRequestMessage(HttpMethod.Get, "/explore");
        first.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
        using var page = await client.SendAsync(first);
        Assert.NotNull(page.Headers.ETag);

        using var again = new HttpRequestMessage(HttpMethod.Get, "/explore");
        again.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("br"));
        again.Headers.IfNoneMatch.Add(page.Headers.ETag);
        using var notModified = await client.SendAsync(again);
        Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);

        foreach (var url in new[] { "/explore", "/nope" })
        {
            using var head = new HttpRequestMessage(HttpMethod.Head, url);
            head.Headers.AcceptEncoding.Add(new StringWithQualityHeaderValue("gzip"));
            using var res = await client.SendAsync(head);
            Assert.True(res.StatusCode is HttpStatusCode.OK or HttpStatusCode.NotFound, $"HEAD {url} -> {(int)res.StatusCode}");
            Assert.Empty(await res.Content.ReadAsByteArrayAsync());
        }
    }

    [Fact]
    public void Origin_compression_covers_exactly_the_content_type_that_forbids_edge_transformation() =>
        Assert.Equal(["text/html"], WebPages.OriginCompressedMimeTypes);

    [MySqlFact]
    public async Task Admin_entry_redirects_to_the_admin_ui()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var res = await client.GetAsync("/admin");
        Assert.Equal(HttpStatusCode.Redirect, res.StatusCode);
        Assert.Equal(WebPages.AdminIndex, res.Headers.Location?.OriginalString);
    }

    [MySqlFact]
    public async Task Post_to_a_page_is_not_served()
    {
        using var factory = new HostFactory(db);
        using var client = Client(factory);
        using var res = await client.PostAsync("/explore", new StringContent("x", new MediaTypeHeaderValue("text/plain")));
        Assert.NotEqual(HttpStatusCode.OK, res.StatusCode);
    }

    [Theory]
    [InlineData("/api", true)]
    [InlineData("/api/v1/apps", true)]
    [InlineData("/API/v1/apps", true)]
    [InlineData("/health/ready", true)]
    [InlineData("/g/20261217/repo.json", true)]
    [InlineData("/custom/altstore.json", true)]
    [InlineData("/metrics", true)]
    [InlineData("/repo.json", true)]
    [InlineData("/repo.esign.json", true)]
    [InlineData("/sources.json", true)]
    [InlineData("/manifest.json", true)]
    [InlineData("/status.json", true)]
    [InlineData("/api-docs", false)]
    [InlineData("/games", false)]
    [InlineData("/status", false)]
    [InlineData("/sources", false)]
    [InlineData("/custom", true)]
    [InlineData("/customize", false)]
    [InlineData("/nope", false)]
    public void Reserved_paths_are_recognized(string path, bool reserved) =>
        Assert.Equal(reserved, WebPages.IsReserved(new PathString(path)));

    [Theory]
    [InlineData(null, "no-transform")]
    [InlineData("", "no-transform")]
    [InlineData("no-cache", "no-cache, no-transform")]
    [InlineData("public, max-age=300, must-revalidate", "public, max-age=300, must-revalidate, no-transform")]
    [InlineData("public, max-age=60,", "public, max-age=60, no-transform")]
    [InlineData("no-store, no-transform", "no-store, no-transform")]
    [InlineData("private, No-Transform", "private, No-Transform")]
    public void No_transform_is_merged_into_existing_directives_once(string? existing, string expected) =>
        Assert.Equal(expected, WebPages.WithNoTransform(existing));

    [Fact]
    public void Html_cache_policies_forbid_transformation()
    {
        Assert.Contains("no-transform", WebPages.HtmlCacheControl, StringComparison.Ordinal);
        Assert.Contains("must-revalidate", WebPages.HtmlCacheControl, StringComparison.Ordinal);
        Assert.Equal("no-cache, no-transform", WebPages.NotFoundCacheControl);
        Assert.Equal(WebPages.HtmlCacheControl, WebPages.CacheControlFor(new PathString("/admin/login.html")));
        Assert.DoesNotContain("no-transform", WebPages.CacheControlFor(new PathString("/js/ui.js")), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/lib/jquery/jquery.min.js", "public, max-age=2592000")]
    [InlineData("/shared/css/tokens.css", "public, max-age=604800")]
    [InlineData("/admin/index.html", WebPages.HtmlCacheControl)]
    [InlineData("/js/api.js", WebPages.OwnAssetCacheControl)]
    [InlineData("/js/pages/sources.js", WebPages.OwnAssetCacheControl)]
    [InlineData("/css/site.css", WebPages.OwnAssetCacheControl)]
    [InlineData("/css/pages/sources.css", WebPages.OwnAssetCacheControl)]
    [InlineData("/img/logo.svg", "public, max-age=3600")]
    [InlineData("/admin/js/admin.js", "public, max-age=3600")]
    public void Cache_policy_by_path(string path, string expected) =>
        Assert.Equal(expected, WebPages.CacheControlFor(new PathString(path)));

    /// <summary>An hour of max-age on files without a version in their address let a browser pair a new page script
    /// with the ui.js it kept from before a deployment.</summary>
    [Fact]
    public void Own_scripts_and_stylesheets_are_revalidated_on_every_load() =>
        Assert.Equal("public, max-age=0, must-revalidate", WebPages.OwnAssetCacheControl);

    [Fact]
    public void Every_route_points_at_an_existing_page()
    {
        var root = Path.Combine(FindRepoRoot(), "src", "IPAHub.Host", "wwwroot");
        foreach (var (route, file) in WebPages.Routes)
            Assert.True(File.Exists(Path.Combine(root, file)), $"{route} -> {file}");
        Assert.True(File.Exists(Path.Combine(root, WebPages.NotFoundFile)));
        Assert.Equal(CleanUrls.Length - 1, WebPages.Routes.Count); // CleanUrls has two /app ids
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "IPAHub.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("IPAHub.slnx not found");
    }
}

/// <summary>A theory that is skipped when no test MySQL server is configured.</summary>
public sealed class MySqlTheoryAttribute : TheoryAttribute
{
    public MySqlTheoryAttribute()
    {
        if (!MySqlFixture.Available) Skip = "IPAHUB_TEST_MYSQL is not set.";
    }
}
