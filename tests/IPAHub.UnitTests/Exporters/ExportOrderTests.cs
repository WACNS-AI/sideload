using System.Text.Json;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Exporters;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Exporters;

/// <summary>
/// The order of listings in a feed. Installers show it as it is, and LiveContainer shows only the first 50 listings of a
/// source, so every feed starts with the most recently updated ones unless the request asks for another order.
/// </summary>
public class ExportOrderTests
{
    private static ExportApp App(long id, string name, int day, double? score = null) => new()
    {
        ApplicationId = id,
        VariantId = id * 10,
        Name = name,
        BundleId = "com.order.a" + id,
        Category = AppCategory.Apps,
        QualityScore = score,
        SourceIds = [1],
        UpdatedAt = new DateTimeOffset(2026, 11, day, 0, 0, 0, TimeSpan.Zero),
        Versions = [new ExportVersion(id, "1.0", null, new DateTimeOffset(2026, 11, day, 0, 0, 0, TimeSpan.Zero), "https://dl.example.com/a.ipa", null, null, null, null, 1)],
    };

    private static List<string> Names(ExportFilter filter, params ExportApp[] apps) =>
        filter.Apply(ExportFixtures.Snapshot(apps)).Select(a => a.Name).ToList();

    [Fact]
    public void The_default_order_is_most_recently_updated_first_then_ids() =>
        Assert.Equal(["Zebra", "Tie one", "Tie two", "!Download"],
            Names(new ExportFilter { Key = "all" }, App(1, "!Download", 1), App(3, "Tie two", 5), App(2, "Tie one", 5), App(4, "Zebra", 9)));

    [Fact]
    public void Every_standard_edition_uses_the_default_order() =>
        Assert.All(new DefaultEditionCatalog().Editions, e => Assert.Equal(ExportSort.Updated, e.Filter.Sort));

    [Theory]
    [InlineData("altstore-full")]
    [InlineData("livecontainer")]
    [InlineData("feather")]
    [InlineData("ksign")]
    [InlineData("esign")]
    [InlineData("altstore")]
    [InlineData("sidestore")]
    [InlineData("scarlet")]
    public void Every_format_writes_the_listings_in_the_order_it_is_given(string key)
    {
        ICatalogExporter exporter = key switch
        {
            "altstore-full" => new AltStoreFullExporter(),
            "livecontainer" => new LiveContainerExporter(),
            "feather" => new FeatherExporter(),
            "ksign" => new KSignExporter(),
            "esign" => new ESignExporter(),
            "sidestore" => new SideStoreExporter(),
            "scarlet" => new ScarletExporter(),
            _ => new AltStoreExporter(),
        };
        var root = ExportFixtures.Parse(ExportFixtures.Export(exporter, [App(1, "Alpha", 1), App(2, "Zulu", 9), App(3, "Mike", 5)]));
        var items = key == "scarlet" ? root.GetProperty("Other") : root.GetProperty("apps");
        Assert.Equal(["Zulu", "Mike", "Alpha"], items.EnumerateArray().Select(a => a.GetProperty("name").GetString()));
    }

    [Fact]
    public void Name_order_ignores_case_and_puts_letters_before_digits_before_symbols() =>
        Assert.Equal(["alpha", "Beta", "闲阅", "007", "2FA", "!Download", "(P)root"],
            Names(new ExportFilter { Key = "custom", Sort = ExportSort.Name }, App(1, "!Download", 9), App(2, "2FA", 8), App(3, "Beta", 7),
                App(4, "007", 6), App(5, "alpha", 5), App(6, "闲阅", 4), App(7, "(P)root", 3)));

    [Fact]
    public void Score_order_is_highest_first_with_unknown_last_and_ties_by_recency() =>
        Assert.Equal(["High", "Tie new", "Tie old", "Unknown"],
            Names(new ExportFilter { Key = "custom", Sort = ExportSort.Score }, App(1, "Tie old", 1, 70), App(2, "Unknown", 9), App(3, "Tie new", 5, 70),
                App(4, "High", 2, 90)));

    [Theory]
    [InlineData(ExportSort.Name)]
    [InlineData(ExportSort.Score)]
    public void The_limit_keeps_the_most_recently_updated_whatever_the_order(ExportSort sort) =>
        Assert.Equal(["B new", "C new"],
            Names(new ExportFilter { Key = "custom", Sort = sort, Limit = 2 }, App(1, "A old", 1, 99), App(2, "C new", 9, 10), App(3, "B new", 8, 20)));
}
