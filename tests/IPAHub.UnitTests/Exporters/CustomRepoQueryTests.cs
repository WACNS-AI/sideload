using IPAHub.Application.Publication.Custom;
using IPAHub.Domain;
using Microsoft.Extensions.Primitives;

namespace IPAHub.UnitTests.Exporters;

public class CustomRepoQueryTests
{
    private static CustomRepoParseResult Parse(string installer, string query)
    {
        var pairs = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(query);
        return CustomRepoQueryParser.Parse(installer, pairs);
    }

    private static CustomRepoQuery Valid(string installer, string query)
    {
        var r = Parse(installer, query);
        Assert.True(r.IsValid, string.Join("; ", r.Errors.Select(e => e.Key + ": " + string.Join(",", e.Value))));
        return r.Query!;
    }

    private static void Invalid(string query, string param)
    {
        var r = Parse("feather", query);
        Assert.False(r.IsValid);
        Assert.False(r.UnknownInstaller);
        Assert.Contains(param, r.Errors.Keys);
    }

    [Fact]
    public void Empty_query_uses_defaults()
    {
        var q = Valid("feather", "");
        Assert.Equal(1000, q.Limit);
        Assert.Null(q.Categories);
        Assert.False(q.VerifiedOnly);
        Assert.Equal("limit=1000", q.CanonicalQuery);
        Assert.Equal("feather?limit=1000", q.CacheKey);
    }

    [Fact]
    public void Equivalent_requests_have_the_same_canonical_key()
    {
        var a = Valid("Feather", "categories=games,apps&limit=1000&verified=false&sources=2,1,2&minScore=70");
        var b = Valid("feather", "SOURCES=1,2&minScore=70.0&categories=Apps,GAMES,games");
        var c = Valid("feather", "minscore=70.000&sources=2,1&categories=apps,games");
        Assert.Equal("categories=apps,games&limit=1000&minScore=70&sources=1,2", a.CanonicalQuery);
        Assert.Equal(a.CacheKey, b.CacheKey);
        Assert.Equal(a.CacheKey, c.CacheKey);
        Assert.NotEqual(a.CacheKey, Valid("esign", "categories=games,apps&minScore=70&sources=1,2").CacheKey);
    }

    [Fact]
    public void Full_query_is_parsed_and_mapped_to_the_export_filter()
    {
        var q = Valid("scarlet", "categories=games,developer-tools,unknown&limit=25&updatedWithin=30&minScore=72.5&sources=7,3&verified=true");
        Assert.Equal("categories=developer-tools,games,unknown&limit=25&minScore=72.5&sources=3,7&updatedWithin=30&verified=true", q.CanonicalQuery);
        var f = q.ToFilter();
        Assert.Equal("custom", f.Key);
        Assert.Equal(new HashSet<AppCategory> { AppCategory.Games, AppCategory.DeveloperTools, AppCategory.Unknown }, f.Categories);
        Assert.Equal(25, f.Limit);
        Assert.Equal(30, f.UpdatedWithinDays);
        Assert.Equal(72.5, f.MinScore);
        Assert.Equal(new HashSet<long> { 3, 7 }, f.SourceIds);
        Assert.True(f.VerifiedOnly);
        Assert.Null(f.MaxVersionsPerApp);
    }

    [Theory]
    [InlineData("altstore")]
    [InlineData("sidestore")]
    [InlineData("livecontainer")]
    [InlineData("feather")]
    [InlineData("esign")]
    [InlineData("ksign")]
    [InlineData("scarlet")]
    public void Every_installer_key_is_accepted(string installer) => Assert.Equal(installer, Valid(installer, "").Installer);

    [Theory]
    [InlineData("altstore-full")]
    [InlineData("repo")]
    [InlineData("")]
    [InlineData("../etc")]
    public void Unknown_installer_is_reported_separately(string installer)
    {
        var r = Parse(installer, "");
        Assert.False(r.IsValid);
        Assert.True(r.UnknownInstaller);
    }

    [Theory]
    [InlineData("limit=0", "limit")]
    [InlineData("limit=1001", "limit")]
    [InlineData("limit=-5", "limit")]
    [InlineData("limit=abc", "limit")]
    [InlineData("limit=10.5", "limit")]
    [InlineData("limit=", "limit")]
    [InlineData("updatedWithin=0", "updatedWithin")]
    [InlineData("updatedWithin=366", "updatedWithin")]
    [InlineData("minScore=101", "minScore")]
    [InlineData("minScore=-1", "minScore")]
    [InlineData("minScore=NaN", "minScore")]
    [InlineData("minScore=1e2", "minScore")]
    [InlineData("sources=0", "sources")]
    [InlineData("sources=1,x", "sources")]
    [InlineData("verified=maybe", "verified")]
    [InlineData("categories=games,shoes", "categories")]
    [InlineData("categories=games,,apps", "categories")]
    [InlineData("limit=5&limit=6", "limit")]
    [InlineData("format=xml", "format")]
    public void Invalid_values_are_reported_per_parameter(string query, string param) => Invalid(query, param);

    [Fact]
    public void At_most_fifty_sources()
    {
        Valid("feather", "sources=" + string.Join(',', Enumerable.Range(1, 50)));
        Invalid("sources=" + string.Join(',', Enumerable.Range(1, 51)), "sources");
    }

    [Fact]
    public void Error_messages_do_not_echo_raw_input()
    {
        var r = Parse("feather", "categories=%3Cscript%3Ealert(1)%3C%2Fscript%3E" + new string('x', 100));
        var message = Assert.Single(r.Errors["categories"]);
        Assert.True(message.Length < 200);
        Assert.DoesNotContain(new string('x', 60), message, StringComparison.Ordinal);
    }

    [Fact]
    public void Overlong_values_are_rejected()
    {
        var pairs = new Dictionary<string, StringValues> { ["sources"] = new string('1', 2000) };
        var r = CustomRepoQueryParser.Parse("feather", pairs);
        Assert.Contains("sources", r.Errors.Keys);
    }
}
