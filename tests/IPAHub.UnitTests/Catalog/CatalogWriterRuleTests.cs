using IPAHub.Application.Normalization;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.Catalog;

/// <summary>The pure rules of the catalog writer: batching, display precedence, screenshot sets and the eligibility a
/// provenance row seen again ends with.</summary>
public sealed class CatalogWriterRuleTests
{
    private const long Provider = 10;
    private const long Other = 20;

    private static NormalizedListing Listing(string bundle, string key, string name = "App", string? description = null,
        IReadOnlyList<string>? screenshots = null, string? developerKey = null) => new()
    {
        CanonicalBundleId = bundle,
        Name = name,
        OriginalName = name,
        VariantKey = key,
        VariantLabel = key,
        Modification = ModificationType.Unknown,
        Category = AppCategory.Unknown,
        Description = description,
        Screenshots = screenshots ?? [],
        Developer = developerKey,
        DeveloperKey = developerKey,
        Versions = [],
    };

    private static readonly AppDisplay Stored = new("Stored", "Stored sub", "Stored description", "https://img.example.com/stored.png", 1,
        AppCategory.Games, false, Provider);

    private static DisplayInput Incoming(string? description = "New description", IReadOnlyList<string>? shots = null) =>
        new("New", null, description, "https://img.example.com/new.png", 2, AppCategory.Utilities, shots ?? []);

    // ------------------------------------------------------------------ batching

    [Fact]
    public void Batches_are_sorted_by_bundle_and_never_split_a_bundle_id()
    {
        var listings = new[]
        {
            Listing("com.c", "a"), Listing("com.a", "b"), Listing("com.b", "a"), Listing("COM.A", "a"), Listing("com.a", "a"), Listing("com.b", "b"),
        };

        var batches = CatalogWriter.Batches(listings, 2);

        // com.a and COM.A are one bundle id for the database collation: they stay together even over the batch size.
        Assert.Equal(3, batches.Count);
        Assert.All(batches[0], l => Assert.Equal("com.a", l.CanonicalBundleId, ignoreCase: true));
        Assert.Equal(3, batches[0].Count);
        Assert.Equal(["com.b", "com.b"], batches[1].Select(l => l.CanonicalBundleId));
        Assert.Equal(["a", "b"], batches[1].Select(l => l.VariantKey));
        Assert.Equal("com.c", Assert.Single(batches[2]).CanonicalBundleId);
        Assert.Equal(listings.Length, batches.Sum(b => b.Count));
    }

    [Fact]
    public void Batches_of_an_empty_observation_are_empty()
    {
        Assert.Empty(CatalogWriter.Batches([], CatalogWriter.BatchSize));
    }

    [Fact]
    public void Combined_display_takes_the_first_known_value_per_field_in_variant_order()
    {
        var listings = CatalogWriter.Batches(
            [Listing("com.x", "b-plus", "X Plus", "Plus description", ["https://img.example.com/plus.png"], "dev-b"), Listing("com.x", "a-base", "X")],
            10)[0];

        var d = CatalogWriter.CombinedDisplay(listings, new Dictionary<string, long> { ["dev-b"] = 42 });

        Assert.Equal("X", d.Name);
        Assert.Equal("Plus description", d.Description);
        Assert.Equal(["https://img.example.com/plus.png"], d.Screenshots);
        Assert.Equal(42, d.DeveloperId);
    }

    // ------------------------------------------------------------------ display precedence

    [Fact]
    public void Publishable_source_replaces_a_provider_that_is_no_longer_publishable_and_drops_its_values()
    {
        var d = DisplayPrecedence.Decide(Stored, providerPublishable: false, providerAuthoritative: false, Incoming(description: null), Other,
            sourcePublishable: true, sourceAuthoritative: false);

        Assert.Equal(DisplayMode.Replace, d.Mode);
        Assert.Equal("New", d.Display.Name);
        Assert.Null(d.Display.Description);
        Assert.Null(d.Display.Subtitle);
        Assert.Equal(Other, d.Display.DisplaySourceId);
        Assert.Equal(AppCategory.Utilities, d.Display.Category);
    }

    [Fact]
    public void Unknown_provider_is_replaced_by_a_publishable_source()
    {
        var d = DisplayPrecedence.Decide(Stored with { DisplaySourceId = null }, false, false, Incoming(), Other, true, false);

        Assert.Equal(DisplayMode.Replace, d.Mode);
        Assert.Equal(Other, d.Display.DisplaySourceId);
        Assert.Equal("New description", d.Display.Description);
    }

    [Fact]
    public void Source_that_is_not_publishable_never_changes_a_publishable_providers_metadata()
    {
        var gaps = Stored with { Description = null, IconUrl = null };
        var d = DisplayPrecedence.Decide(gaps, providerPublishable: true, providerAuthoritative: false, Incoming(), Other,
            sourcePublishable: false, sourceAuthoritative: true);

        Assert.Equal(DisplayMode.None, d.Mode);
        Assert.Equal(gaps, d.Display);
        Assert.Null(DisplayPrecedence.Screenshots(d, [], ["https://img.example.com/bad.png"], Other));
    }

    [Fact]
    public void Second_publishable_source_only_fills_gaps_unless_it_is_publisher_verified()
    {
        var gaps = Stored with { Description = null };
        var fill = DisplayPrecedence.Decide(gaps, true, false, Incoming(), Other, true, false);
        Assert.Equal(DisplayMode.Fill, fill.Mode);
        Assert.Equal("Stored", fill.Display.Name);
        Assert.Equal("New description", fill.Display.Description);
        Assert.Equal(Provider, fill.Display.DisplaySourceId);
        Assert.Equal(AppCategory.Games, fill.Display.Category);

        var verified = DisplayPrecedence.Decide(Stored, true, false, Incoming(description: null), Other, true, true);
        Assert.Equal(DisplayMode.Replace, verified.Mode);
        Assert.Equal("New", verified.Display.Name);
        Assert.Equal("Stored description", verified.Display.Description); // the old values came from a publishable source
        Assert.Equal(Other, verified.Display.DisplaySourceId);

        var bothVerified = DisplayPrecedence.Decide(Stored, true, true, Incoming(), Other, true, true);
        Assert.Equal(DisplayMode.Fill, bothVerified.Mode);
    }

    [Fact]
    public void Provider_refreshes_its_own_values_and_keeps_those_it_no_longer_states()
    {
        var d = DisplayPrecedence.Decide(Stored, true, false, Incoming(description: null), Provider, true, false);

        Assert.Equal(DisplayMode.Replace, d.Mode);
        Assert.Equal("New", d.Display.Name);
        Assert.Equal("Stored description", d.Display.Description);
        Assert.Equal("Stored sub", d.Display.Subtitle);
    }

    [Fact]
    public void Locked_category_is_never_changed()
    {
        var d = DisplayPrecedence.Decide(Stored with { CategoryLocked = true }, false, false, Incoming(), Other, true, false);
        Assert.Equal(AppCategory.Games, d.Display.Category);
    }

    [Fact]
    public void Without_any_publishable_source_the_old_rule_applies()
    {
        var fill = DisplayPrecedence.Decide(Stored with { Description = null }, false, false, Incoming(), Other, false, false);
        Assert.Equal(DisplayMode.Fill, fill.Mode);
        Assert.Equal("Stored", fill.Display.Name);
        Assert.Equal("New description", fill.Display.Description);

        var verified = DisplayPrecedence.Decide(Stored, false, false, Incoming(), Other, false, true);
        Assert.Equal(DisplayMode.Replace, verified.Mode);
        Assert.Equal(Other, verified.Display.DisplaySourceId);
    }

    [Fact]
    public void While_a_publishable_source_lists_the_application_an_unpublishable_one_changes_nothing()
    {
        // A provider recorded before providers were (NULL), with gaps a non-publishable source could fill.
        var legacy = Stored with { DisplaySourceId = null, Description = null };
        var fill = DisplayPrecedence.Decide(legacy, false, false, Incoming(), Other, false, false, publishableListingExists: true);
        Assert.Equal(DisplayMode.None, fill.Mode);
        Assert.Equal(legacy, fill.Display);

        var verified = DisplayPrecedence.Decide(legacy, false, false, Incoming(), Other, false, true, publishableListingExists: true);
        Assert.Equal(DisplayMode.None, verified.Mode);

        // The recorded provider itself lost its rights while a publishable source still lists the application.
        var ownRefresh = DisplayPrecedence.Decide(Stored, false, false, Incoming(), Provider, false, false, publishableListingExists: true);
        Assert.Equal(DisplayMode.None, ownRefresh.Mode);
        Assert.Equal(Stored, ownRefresh.Display);

        // Nothing publishable lists it: the old rule.
        Assert.Equal(DisplayMode.Fill, DisplayPrecedence.Decide(legacy, false, false, Incoming(), Other, false, false).Mode);
    }

    // ------------------------------------------------------------------ screenshots

    [Fact]
    public void Replacing_source_replaces_the_screenshot_set_and_a_same_set_is_left_alone()
    {
        var d = DisplayPrecedence.Decide(Stored, false, false, Incoming(shots: ["https://img.example.com/1.png"]), Other, true, false);
        var stored = new List<(string, long?)> { ("https://img.example.com/old.png", Provider) };

        Assert.Equal(["https://img.example.com/1.png"], DisplayPrecedence.Screenshots(d, stored, ["https://img.example.com/1.png"], Other));
        Assert.Null(DisplayPrecedence.Screenshots(d, [("https://img.example.com/1.png", Other)], ["https://img.example.com/1.png"], Other));
    }

    [Fact]
    public void Replacing_source_without_screenshots_drops_a_set_it_may_not_keep()
    {
        var takeOver = DisplayPrecedence.Decide(Stored, false, false, Incoming(), Other, true, false);
        Assert.Equal([], DisplayPrecedence.Screenshots(takeOver, [("https://img.example.com/old.png", Provider)], [], Other));

        var refresh = DisplayPrecedence.Decide(Stored, true, false, Incoming(), Provider, true, false);
        Assert.Null(DisplayPrecedence.Screenshots(refresh, [("https://img.example.com/old.png", Provider)], [], Provider));
    }

    [Fact]
    public void Filling_source_adds_screenshots_only_when_none_are_stored()
    {
        var fill = DisplayPrecedence.Decide(Stored, true, false, Incoming(), Other, true, false);
        Assert.Null(DisplayPrecedence.Screenshots(fill, [("https://img.example.com/old.png", Provider)], ["https://img.example.com/2.png"], Other));
        Assert.Equal(["https://img.example.com/2.png"], DisplayPrecedence.Screenshots(fill, [], ["https://img.example.com/2.png"], Other));
    }

    [Fact]
    public void Filling_source_replaces_a_set_from_a_source_that_is_not_publishable_now()
    {
        var fill = DisplayPrecedence.Decide(Stored, true, false, Incoming(), Other, true, false);
        // The stored set came from a source that became Unlisted (or lost its rights): it is never shown, so it is no set.
        Assert.Equal(["https://img.example.com/2.png"], DisplayPrecedence.Screenshots(fill, [("https://img.example.com/old.png", Provider)],
            ["https://img.example.com/2.png"], Other, storedPublishable: false));
        // Without screenshots of its own the filling source leaves it alone.
        Assert.Null(DisplayPrecedence.Screenshots(fill, [("https://img.example.com/old.png", Provider)], [], Other, storedPublishable: false));
    }

    // ------------------------------------------------------------------ eligibility

    [Theory]
    [InlineData(Eligibility.Eligible, null, true, Eligibility.Eligible)]
    [InlineData(Eligibility.PendingReview, null, true, Eligibility.Eligible)]
    [InlineData(Eligibility.PendingReview, null, false, Eligibility.PendingReview)]
    [InlineData(Eligibility.Absent, null, false, Eligibility.PendingReview)]
    [InlineData(Eligibility.Absent, null, true, Eligibility.Eligible)]
    [InlineData(Eligibility.Eligible, Eligibility.Excluded, true, Eligibility.Excluded)]
    [InlineData(Eligibility.TakenDown, Eligibility.Excluded, true, Eligibility.TakenDown)]
    [InlineData(Eligibility.Excluded, Eligibility.TakenDown, true, Eligibility.TakenDown)]
    [InlineData(Eligibility.Excluded, null, true, Eligibility.Excluded)]
    public void Eligibility_of_a_row_seen_again_matches_the_upsert(Eligibility before, Eligibility? imposed, bool permitted, Eligibility expected)
    {
        Assert.Equal(expected, ObservationEligibility.After(before, imposed, permitted));
    }
}
