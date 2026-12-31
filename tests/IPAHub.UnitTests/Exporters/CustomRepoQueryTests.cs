using IPAHub.Application.Publication;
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
    public void Sort_is_canonical_between_minScore_and_sources_and_its_default_is_dropped()
    {
        var q = Valid("feather", "sources=3&SORT=Name&minScore=60");
        Assert.Equal("limit=1000&minScore=60&sort=name&sources=3", q.CanonicalQuery);
        Assert.Equal(ExportSort.Name, q.ToFilter().Sort);
        Assert.Equal(ExportSort.Score, Valid("feather", "sort=score").ToFilter().Sort);

        // The default is not written: every feed URL, identifier and cache key from before the parameter stays the same.
        Assert.Equal("feather?limit=1000", Valid("feather", "sort=updated").CacheKey);
        Assert.Equal(ExportSort.Updated, Valid("feather", "").ToFilter().Sort);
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
    [InlineData("sort=created", "sort")]
    [InlineData("sort=1", "sort")]
    [InlineData("sort=name,score", "sort")]
    [InlineData("sort=name&sort=score", "sort")]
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

    [Theory]
    [InlineData("feather", "")]
    [InlineData("altstore", "categories=games,developer-tools,unknown&limit=25&updatedWithin=30&minScore=72.5&sources=7,3&verified=true")]
    [InlineData("sidestore", "minScore=0.125&categories=apps")]
    [InlineData("scarlet", "sources=10,2,33&limit=1")]
    [InlineData("livecontainer", "sort=name&minScore=60&sources=4")]
    public void The_canonical_path_parses_back_to_the_same_query(string installer, string query)
    {
        var q = Valid(installer, query);
        Assert.Matches("^[A-Za-z0-9.,=_-]+$", q.CanonicalPath); // nothing that needs percent-encoding
        Assert.DoesNotContain('&', q.CanonicalPath);
        Assert.DoesNotContain(';', q.CanonicalPath); // RFC 1808 parsers cut a path at ';'
        var back = CustomRepoQueryParser.ParsePath(installer, q.CanonicalPath);
        Assert.True(back.IsValid);
        Assert.Equal(q.CacheKey, back.Query!.CacheKey);
        // AltStore and SideStore lowercase the path for identity; the lowercased path still means the same filter.
        Assert.Equal(q.CacheKey, CustomRepoQueryParser.ParsePath(installer, q.CanonicalPath.ToLowerInvariant()).Query!.CacheKey);
    }

    [Fact]
    public void Different_filters_have_different_lowercased_paths()
    {
        var queries = new[] { "", "limit=999", "categories=games", "categories=apps", "categories=apps,games", "minScore=1", "minScore=1.5", "sources=1",
            "sources=1,2", "sources=12", "updatedWithin=1", "updatedWithin=10", "verified=true", "categories=games&verified=true" };
        var paths = queries.Select(q => Valid("altstore", q).CanonicalPath.ToLowerInvariant()).ToList();
        Assert.Equal(paths.Count, paths.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [InlineData("limit=5__categories=games", "filters")]
    [InlineData("limit", "filters")]
    [InlineData("=5", "filters")]
    [InlineData("", "filters")]
    [InlineData("limit=1_limit=2", "limit")]
    [InlineData("limit=1_LIMIT=2", "limit")]
    [InlineData("limit=0", "limit")]
    [InlineData("format=xml", "format")]
    [InlineData("categories=games,shoes", "categories")]
    public void Invalid_paths_are_reported_per_parameter(string path, string param)
    {
        var r = CustomRepoQueryParser.ParsePath("feather", path);
        Assert.False(r.IsValid);
        Assert.False(r.UnknownInstaller);
        Assert.Contains(param, r.Errors.Keys);
    }

    [Fact]
    public void Path_form_reports_an_unknown_installer_separately()
    {
        var r = CustomRepoQueryParser.ParsePath("altstore-full", "limit=5");
        Assert.True(r.UnknownInstaller);
    }

    [Fact]
    public void Validation_errors_are_bounded_whatever_the_number_of_unknown_parameters()
    {
        // Review finding: one error per unknown parameter turned a small request into a 200+ KB problem document.
        var query = string.Join('&', Enumerable.Range(0, 2000).Select(i => $"a{i}=")) + "&limit=0";
        var r = Parse("feather", query);
        Assert.False(r.IsValid);
        Assert.Equal(CustomRepoQueryParser.MaxUnknownListed, r.Errors.Keys.Count(k => k.StartsWith('a')));
        Assert.Contains("1997 more unknown parameters", Assert.Single(r.Errors["parameters"]), StringComparison.Ordinal);
        Assert.Contains("limit", r.Errors.Keys);
        Assert.True(System.Text.Json.JsonSerializer.Serialize(r.Errors).Length < 1500);
    }

    [Fact]
    public void A_parameter_repeated_in_many_spellings_gives_one_message()
    {
        var pairs = Enumerable.Range(0, 500).Select(i => new KeyValuePair<string, StringValues>(i % 2 == 0 ? "limit" : "LIMIT", "1"))
            .Concat(Enumerable.Range(0, 500).Select(i => new KeyValuePair<string, StringValues>("Limit", new StringValues(["1", "2"]))));
        var r = CustomRepoQueryParser.Parse("feather", pairs);
        Assert.Single(r.Errors["limit"]);
    }

    [Fact]
    public void Unknown_categories_are_reported_in_one_short_message()
    {
        var r = Parse("feather", "categories=" + string.Join(',', Enumerable.Range(0, 200).Select(i => "x" + i)) + ",games");
        var message = Assert.Single(r.Errors["categories"]);
        Assert.Contains("'x0', 'x1', 'x2' and 197 more", message, StringComparison.Ordinal);
        Assert.DoesNotContain("x3", message, StringComparison.Ordinal);
        Assert.True(message.Length < 250);
    }

    [Fact]
    public void Overlong_values_are_rejected()
    {
        var pairs = new Dictionary<string, StringValues> { ["sources"] = new string('1', 2000) };
        var r = CustomRepoQueryParser.Parse("feather", pairs);
        Assert.Contains("sources", r.Errors.Keys);
    }
}
