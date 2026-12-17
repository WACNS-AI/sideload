using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.Api;

public class SearchTermsTests
{
    [Theory]
    [InlineData("youtube plus", "+youtube* +plus*")]
    [InlineData("YouTube", "+youtube*")]
    [InlineData("+delta -emulator", "+delta* +emulator*")]
    [InlineData("\"quoted phrase\"", "+quoted* +phrase*")]
    [InlineData("(group) ~tilde <less >more @distance*", "+group* +tilde* +less* +more* +distance*")]
    [InlineData("x' OR 1=1; DROP TABLE Applications; --", "+drop* +table* +applications*")]
    [InlineData("com.example.alpha", "+example* +alpha*")] // "com" is an InnoDB stopword
    [InlineData("the app of the year", "+app* +year*")]
    [InlineData("emulator emulator EMULATOR", "+emulator*")]
    [InlineData("café_tool", "+café_tool*")]
    public void Builds_a_safe_boolean_query(string input, string expected) => Assert.Equal(expected, SearchTerms.Parse(input).BooleanQuery);

    [Fact]
    public void Output_contains_only_word_characters_and_operators_we_add()
    {
        var hostile = "+-><()~*\"@ \\ ' ; % _ \u0000 ‮ abc" + new string('z', 200)[..150];
        var q = SearchTerms.Parse(hostile).BooleanQuery!;
        Assert.Matches(@"^(\+[\p{L}\p{N}_]+\*)( \+[\p{L}\p{N}_]+\*)*$", q);
    }

    [Fact]
    public void Detects_an_exact_bundle_id()
    {
        var s = SearchTerms.Parse("  Com.Example.Alpha ");
        Assert.Equal("com.example.alpha", s.ExactBundleId);
        Assert.Null(SearchTerms.Parse("youtube plus").ExactBundleId);
    }

    [Fact]
    public void A_bundle_id_made_only_of_stopwords_is_still_searchable_by_exact_match()
    {
        var s = SearchTerms.Parse("com.the");
        Assert.Null(s.BooleanQuery);
        Assert.Equal("com.the", s.ExactBundleId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("a")]
    [InlineData("ab")] // too short to index, not a bundle id
    [InlineData("the of")] // stopwords only
    [InlineData("+ - ( )")]
    public void Rejects_empty_or_unsearchable(string? input) =>
        Assert.Equal("q", Assert.Throws<QueryValidationException>(() => SearchTerms.Parse(input)).Parameter);

    [Fact]
    public void Rejects_overlong_queries() =>
        Assert.Throws<QueryValidationException>(() => SearchTerms.Parse(new string('a', SearchTerms.MaxQueryLength + 1)));

    [Fact]
    public void Caps_term_count_and_length()
    {
        var s = SearchTerms.Parse(string.Join(' ', Enumerable.Range(0, 20).Select(i => "word" + i)));
        Assert.Equal(SearchTerms.MaxTerms, s.Terms.Count);
        var longWord = SearchTerms.Parse(new string('q', 150));
        Assert.Equal(SearchTerms.MaxTokenLength, Assert.Single(longWord.Terms).Length);
    }
}
