using IPAHub.Application.Sources;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Adapters;

public class AdapterContextTests
{
    [Fact]
    public void Reads_settings()
    {
        var c = AdapterContext.FromSettings("""
            {"bundleId":"org.example.app","name":"App","developer":"Dev","iconUrl":"https://e.example.org/i.png",
             "category":"Games","modification":"opensource","includePrereleases":false,"assetPattern":"*.ipa","other":1}
            """, "Source", "https://api.github.com/repos/o/r/releases");
        Assert.Equal("org.example.app", c.BundleId);
        Assert.Equal("App", c.Name);
        Assert.Equal("Dev", c.Developer);
        Assert.Equal("https://e.example.org/i.png", c.IconUrl);
        Assert.Equal("Games", c.Category);
        Assert.Equal(ModificationType.OpenSource, c.Modification);
        Assert.False(c.IncludePrereleases);
        Assert.Equal("*.ipa", c.AssetPattern);
        Assert.Equal("Source", c.SourceName);
    }

    [Fact]
    public void Nested_adapter_object_is_read()
    {
        var c = AdapterContext.FromSettings("""{"pollHint":5,"adapter":{"bundleIdentifier":"org.example.n","appName":"N"}}""");
        Assert.Equal("org.example.n", c.BundleId);
        Assert.Equal("N", c.Name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"bundleId\":5}")]
    [InlineData("{\"bundleId\":\"bad id\",\"iconUrl\":\"javascript:x\",\"modification\":\"1\"}")]
    [InlineData("{\"modification\":\"Superb\",\"includePrereleases\":\"maybe\"}")]
    public void Bad_settings_give_empty_values_never_throw(string? json)
    {
        var c = AdapterContext.FromSettings(json, "S");
        Assert.Null(c.BundleId);
        Assert.Null(c.IconUrl);
        Assert.Equal(ModificationType.Unknown, c.Modification);
        Assert.True(c.IncludePrereleases);
        Assert.Equal("S", c.SourceName);
    }
}
