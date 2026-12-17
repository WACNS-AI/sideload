using System.Text;
using System.Text.Json;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Adapters;

namespace IPAHub.UnitTests.Adapters;

/// <summary>ParseLimits (spec §14) are honoured by every adapter.</summary>
public class LimitsTests
{
    private static string AltStoreApps(int n, int versions = 1, string extra = "") =>
        "{\"name\":\"L\",\"apps\":[" + string.Join(',', Enumerable.Range(0, n).Select(i =>
            $"{{\"name\":\"App {i}\",\"bundleIdentifier\":\"org.example.a{i}\"{extra},\"versions\":[" +
            string.Join(',', Enumerable.Range(0, versions).Select(v => $"{{\"version\":\"{v}\",\"downloadURL\":\"https://x.example.org/{i}/{v}.ipa\"}}")) +
            "]}")) + "]}";

    private static string ESignApps(int n, string extra = "") =>
        "{\"name\":\"L\",\"apps\":[" + string.Join(',', Enumerable.Range(0, n).Select(i =>
            $"{{\"name\":\"App {i}\",\"bundleIdentifier\":\"org.example.e{i}\",\"version\":\"1\",\"down\":\"https://x.example.org/{i}.ipa\"{extra}}}")) + "]}";

    private static string ScarletApps(int n, string extra = "") =>
        "{\"META\":{\"repoName\":\"L\"},\"A\":[" + string.Join(',', Enumerable.Range(0, n).Select(i =>
            $"{{\"name\":\"App {i}\",\"bundleID\":\"org.example.s{i}\",\"version\":\"1\",\"down\":\"https://x.example.org/{i}.ipa\"{extra}}}")) + "]," +
        "\"B\":[{\"name\":\"B\",\"bundleID\":\"org.example.b\",\"version\":\"1\",\"down\":\"https://x.example.org/b.ipa\"}]}";

    [Fact]
    public void Entry_limit_for_flat_formats()
    {
        var limits = ParseLimits.Default with { MaxEntries = 5 };
        using var a = JsonDocument.Parse(AltStoreApps(20));
        using var e = JsonDocument.Parse(ESignApps(20));
        using var s = JsonDocument.Parse(ScarletApps(20));
        Assert.Equal(5, new AltStoreAdapter().Parse(a.RootElement, limits).Entries.Count);
        Assert.Equal(5, new ESignAdapter().Parse(e.RootElement, limits).Entries.Count);
        var sp = new ScarletAdapter().Parse(s.RootElement, limits);
        Assert.Equal(5, sp.Entries.Count);
        Assert.DoesNotContain(sp.Entries, x => x.BundleId == "org.example.b"); // limit spans sections
    }

    [Fact]
    public void Version_limit()
    {
        using var a = JsonDocument.Parse(AltStoreApps(1, versions: 50));
        var p = new AltStoreAdapter().Parse(a.RootElement, ParseLimits.Default with { MaxVersionsPerEntry = 7 });
        Assert.Equal(7, p.Entries.Single().Versions.Count);
        Assert.Contains(p.Issues, i => i.Code == "version_limit");
    }

    [Fact]
    public void String_limit_caps_long_text()
    {
        var huge = new string('x', 200_000);
        var limits = ParseLimits.Default with { MaxStringLength = 100 };
        var extra = $",\"localizedDescription\":\"{huge}\",\"description\":\"{huge}\",\"name2\":\"{huge}\"";
        using var a = JsonDocument.Parse(AltStoreApps(1, extra: extra));
        using var e = JsonDocument.Parse(ESignApps(1, extra));
        using var s = JsonDocument.Parse(ScarletApps(1, extra));
        foreach (var (adapter, doc) in new (ISourceAdapter, JsonDocument)[] { (new AltStoreAdapter(), a), (new ESignAdapter(), e), (new ScarletAdapter(), s) })
        {
            var entry = adapter.Parse(doc.RootElement, limits).Entries[0];
            Assert.Equal(100, entry.Description!.Length);
            Assert.True(entry.Name.Length <= 100);
            Assert.True(entry.RawJson is null || entry.RawJson.Length <= 4096);
        }
    }

    [Fact]
    public void Huge_names_are_capped_by_field_limits()
    {
        var huge = new string('n', 100_000);
        using var e = JsonDocument.Parse($"{{\"apps\":[{{\"name\":\"{huge}\",\"bundleIdentifier\":\"org.example.h\",\"version\":\"{huge}\",\"down\":\"https://x.example.org/h.ipa\"}}]}}");
        var entry = new ESignAdapter().Parse(e.RootElement, ParseLimits.Default).Entries.Single();
        Assert.Equal(200, entry.Name.Length);
        Assert.Equal(100, entry.Versions[0].VersionRaw.Length);
    }

    [Fact]
    public void Screenshot_limit()
    {
        var shots = string.Join(',', Enumerable.Range(0, 100).Select(i => $"\"https://x.example.org/s{i}.png\""));
        var extra = $",\"screenshots\":[{shots}],\"screenshotURLs\":[{shots}]";
        var limits = ParseLimits.Default with { MaxScreenshotsPerEntry = 3 };
        using var a = JsonDocument.Parse(AltStoreApps(1, extra: extra));
        using var e = JsonDocument.Parse(ESignApps(1, extra));
        using var s = JsonDocument.Parse(ScarletApps(1, extra));
        Assert.Equal(3, new AltStoreAdapter().Parse(a.RootElement, limits).Entries[0].Screenshots.Count);
        Assert.Equal(3, new ESignAdapter().Parse(e.RootElement, limits).Entries[0].Screenshots.Count);
        Assert.Equal(3, new ScarletAdapter().Parse(s.RootElement, limits).Entries[0].Screenshots.Count);
    }

    [Fact]
    public void Issue_count_is_bounded_for_hostile_documents()
    {
        var sb = new StringBuilder("{\"apps\":[");
        for (var i = 0; i < 100_000; i++) sb.Append(i == 0 ? "1" : ",1");
        sb.Append("]}");
        using var doc = JsonDocument.Parse(sb.ToString());
        foreach (var adapter in new ISourceAdapter[] { new AltStoreAdapter(), new ESignAdapter() })
        {
            var p = adapter.Parse(doc.RootElement, ParseLimits.Default);
            Assert.Empty(p.Entries);
            Assert.Equal(ParseLimits.Default.MaxIssues + 1, p.Issues.Count);
            Assert.Equal("issue_limit", p.Issues[^1].Code);
        }
    }

    [Fact]
    public void Linked_sources_are_capped_and_deduplicated()
    {
        var urls = string.Join(',', Enumerable.Range(0, 50).Select(i => $"\"https://r{i % 10}.example.org/x.json\""));
        using var doc = JsonDocument.Parse($"{{\"apps\":[],\"sources\":[{urls}]}}");
        Assert.Equal(10, new AltStoreAdapter().Parse(doc.RootElement, ParseLimits.Default).LinkedSources.Count);
        Assert.Equal(4, new AltStoreAdapter().Parse(doc.RootElement, ParseLimits.Default with { MaxLinkedSources = 4 }).LinkedSources.Count);
    }
}
