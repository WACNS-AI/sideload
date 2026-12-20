using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.UnlistedFoundation;

/// <summary>Reading <c>Sources.Visibility</c> in code agrees with every SQL copy (<c>Visibility = 'Listed'</c>):
/// Listed only for the name itself, whatever <see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> would accept.</summary>
public class SourceVisibilityTextTests
{
    [Theory]
    [InlineData("Listed")]
    [InlineData("listed")]
    [InlineData("LISTED")]
    public void The_name_in_any_letter_case_is_Listed(string value) => Assert.Equal(SourceVisibility.Listed, SourceVisibilityText.Parse(value));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Unlisted")]
    [InlineData("1")]
    [InlineData("0")]
    [InlineData(" Listed")]
    [InlineData("Listed ")]
    [InlineData("Secret")]
    public void Anything_else_is_Unlisted(string? value) => Assert.Equal(SourceVisibility.Unlisted, SourceVisibilityText.Parse(value));

    [Fact]
    public void EnumText_would_have_read_a_number_and_padded_name_as_Listed()
    {
        // The reason for the strict reader: the lenient one disagrees with SQL on these.
        Assert.Equal(SourceVisibility.Listed, EnumText.Parse<SourceVisibility>("1"));
        Assert.Equal(SourceVisibility.Listed, EnumText.Parse<SourceVisibility>(" Listed"));
    }
}

/// <summary>The public predicate leaves placeholders (<c>UnlistedOnly = 1</c>) out by itself, at every level it joins.</summary>
public class PlaceholderPredicateTests
{
    [Fact]
    public void Every_listing_join_and_version_check_requires_a_version_that_is_not_a_placeholder()
    {
        Assert.Contains("ver.UnlistedOnly = 0", PublishedFilter.ListingJoins("ver", "x_"), StringComparison.Ordinal);
        Assert.StartsWith("ver.UnlistedOnly = 0 AND EXISTS", PublishedFilter.VersionPublished("ver"), StringComparison.Ordinal);
        for (var depth = 1; depth <= ApplicationMerges.MaxDepth; depth++)
        {
            var joins = PublishedFilter.MergedListingJoins("mg_", depth);
            Assert.Contains("mg_ver.UnlistedOnly = 0", joins, StringComparison.Ordinal);
            Assert.Contains("mg_var.UnlistedOnly = 0", joins, StringComparison.Ordinal);
            Assert.EndsWith("a.UnlistedOnly = 0", PublishedFilter.MergedListingFrom("a", "mg_", depth), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void An_application_and_its_variant_must_not_be_placeholders()
    {
        foreach (var sql in new[]
                 {
                     PublishedFilter.OwnListing("a"), PublishedFilter.AppPublished("a"), PublishedFilter.OwnPublished("a"),
                     PublishedFilter.MergeOnlyPublished("a"), PublishedFilter.ListingMax("a", "lm_", "MAX(lm_ver.Id)", "-1"),
                 })
        {
            Assert.Contains("a.UnlistedOnly = 0", sql, StringComparison.Ordinal);
            Assert.Contains("var.UnlistedOnly = 0", sql, StringComparison.Ordinal);
            Assert.Contains("ver.UnlistedOnly = 0", sql, StringComparison.Ordinal);
        }
    }
}
