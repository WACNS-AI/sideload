using System.Text.Json;
using IPAHub.Application.Sources;

namespace IPAHub.UnitTests.Adapters;

public class JsonReadTests
{
    private static JsonElement Obj(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void Lone_surrogate_escapes_never_throw()
    {
        var o = Obj("""{"a":"\ud800","\udc00x":"y","b":"ok 😀"}""");
        Assert.Null(JsonRead.Str(o, 100, "a"));
        Assert.Null(JsonRead.Prop(o, "zzz")); // enumerating the bad property name is safe
        Assert.Equal("ok 😀", JsonRead.Str(o, 100, "b"));
        Assert.Null(JsonRead.Subset(o, ["a", "\udc00x"]));
    }

    [Fact]
    public void Capping_never_splits_a_surrogate_pair()
    {
        var o = Obj("""{"a":"ab😀cd"}""");
        Assert.Equal("ab", JsonRead.Str(o, 3, "a"));
        Assert.Equal("ab😀", JsonRead.Str(o, 4, "a"));
    }

    [Theory]
    [InlineData("""{"d":99999999999999999}""")]
    [InlineData("""{"d":-99999999999999999}""")]
    [InlineData("""{"d":-1}""")]
    [InlineData("""{"d":1e300}""")]
    [InlineData("""{"d":"0001-01-01"}""")]
    [InlineData("""{"d":"9999-12-31T23:59:59Z"}""")]
    [InlineData("""{"d":"yesterday"}""")]
    [InlineData("""{"d":{"x":1}}""")]
    [InlineData("""{"d":"2026-02-30"}""")]
    public void Bad_dates_are_null(string json) => Assert.Null(JsonRead.Date(Obj(json), "d"));

    [Fact]
    public void Dates_fall_through_to_the_next_name()
    {
        var o = Obj("""{"a":"bad","b":1767225600000}""");
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero), JsonRead.Date(o, "a", "b"));
    }

    [Theory]
    [InlineData("""{"s":-5}""")]
    [InlineData("""{"s":0}""")]
    [InlineData("""{"s":"-5"}""")]
    [InlineData("""{"s":"12MB"}""")]
    [InlineData("""{"s":1e300}""")]
    [InlineData("""{"s":-1e300}""")]
    [InlineData("""{"s":true}""")]
    [InlineData("""{"s":[1]}""")]
    public void Bad_sizes_are_null(string json) => Assert.Null(JsonRead.Size(Obj(json), "s"));

    [Fact]
    public void Good_sizes_are_read() => Assert.Equal(1234, JsonRead.Size(Obj("""{"s":"1234"}"""), "s"));

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("JaVaScRiPt:alert(1)")]
    [InlineData("data:text/html,x")]
    [InlineData("http://example.org/a.ipa")]
    [InlineData("ftp://example.org/a.ipa")]
    [InlineData("https://user:pw@example.org/a.ipa")]
    [InlineData("https://user@example.org/a.ipa")]
    [InlineData("//example.org/a.ipa")]
    [InlineData("/relative/a.ipa")]
    [InlineData("itms-services://?action=download-manifest&url=https://example.org/m.plist")]
    [InlineData("file:///etc/passwd")]
    public void Unsafe_urls_are_rejected(string url) => Assert.Null(JsonRead.UrlValue(url));

    [Fact]
    public void Overlong_urls_are_rejected() => Assert.Null(JsonRead.UrlValue("https://example.org/" + new string('a', 5000)));

    [Fact]
    public void Https_urls_keep_their_query() =>
        Assert.Equal("https://example.org/a.ipa?X-Amz-Signature=abc&b=2", JsonRead.UrlValue("https://EXAMPLE.org/a.ipa?X-Amz-Signature=abc&b=2#frag"));

    [Fact]
    public void Wrong_types_are_null()
    {
        var o = Obj("""{"a":{"b":1},"c":[1,2],"d":true,"e":null}""");
        Assert.Null(JsonRead.Str(o, 10, "a", "c", "d", "e"));
        Assert.Null(JsonRead.Url(o, "a", "c"));
        Assert.Null(JsonRead.Bool(o, "a"));
        Assert.Empty(JsonRead.Array(o, "a"));
        Assert.Null(JsonRead.Str(Obj("[1]"), 10, "a"));
    }

    [Fact]
    public void Str_takes_the_first_usable_name()
    {
        var o = Obj("""{"a":"  ","b":{"x":1},"c":"value"}""");
        Assert.Equal("value", JsonRead.Str(o, 10, "a", "b", "c"));
    }

    [Theory]
    [InlineData("sha256:ABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCDEFABCD", "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd")]
    [InlineData("abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd", "abcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcdefabcd")]
    [InlineData("md5:abc", null)]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz", null)]
    public void Sha256_values(string input, string? expected) => Assert.Equal(expected, JsonRead.Sha256Value(input));

    [Fact]
    public void Subset_is_bounded_and_keeps_order()
    {
        var o = Obj($$"""{"a":1,"big":"{{new string('x', 2000)}}","b":"two","c":[1,2]}""");
        Assert.Equal("""{"a":1,"b":"two"}""", JsonRead.Subset(o, ["a", "b", "big"]));
        Assert.Null(JsonRead.Subset(o, ["nothing"]));
        var many = Obj("{" + string.Join(',', Enumerable.Range(0, 50).Select(i => $"\"k{i}\":\"{new string('y', 200)}\"")) + "}");
        var subset = JsonRead.Subset(many, Enumerable.Range(0, 50).Select(i => $"k{i}"), maxBytes: 1000);
        Assert.NotNull(subset);
        Assert.True(subset!.Length <= 1000);
        JsonDocument.Parse(subset).Dispose();
    }

    [Fact]
    public void Wildcards()
    {
        Assert.True(AdapterSupport.WildcardMatch("SampleApp.IPA", "sample*.ipa"));
        Assert.True(AdapterSupport.WildcardMatch("a.ipa", "?.ipa"));
        Assert.False(AdapterSupport.WildcardMatch("SampleApp-NoExt.ipa", "SampleApp.ipa"));
        Assert.True(AdapterSupport.WildcardMatch("x", "*"));
    }

    [Fact]
    public void Modified_labels_are_whole_words_of_labels()
    {
        Assert.True(AdapterSupport.IsModifiedLabel("Tweaked Apps"));
        Assert.True(AdapterSupport.IsModifiedLabel("Games (Modded)"));
        Assert.False(AdapterSupport.IsModifiedLabel("Emulators"));
        Assert.False(AdapterSupport.IsModifiedLabel("Tweakers")); // not a whole-word label
        Assert.False(AdapterSupport.IsModifiedLabel(null));
    }

    [Fact]
    public void Issue_collector_caps()
    {
        var c = new ParseIssueCollector(2);
        for (var i = 0; i < 10; i++) c.Add("$", "x", "m");
        var list = c.ToList();
        Assert.Equal(3, list.Count);
        Assert.Equal("issue_limit", list[^1].Code);
        Assert.Contains("8", list[^1].Message);
    }
}
