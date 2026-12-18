using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.CatalogWriterFixes;

/// <summary>Display fields filled by a source other than the provider carry that source, and do not stay published once
/// it may no longer be published.</summary>
public sealed class DisplayFieldSourceTests
{
    private const long Provider = 10;
    private const long Filler = 20;
    private const long Third = 30;

    /// <summary>The provider stated no subtitle, description or icon; <see cref="Filler"/> filled description and icon.</summary>
    private static readonly AppDisplay Filled = new("App", null, "Filler description", "https://img.example.com/filler.png", null,
        AppCategory.Games, false, Provider, DescriptionSourceId: Filler, IconSourceId: Filler);

    private static DisplayInput Offer(string? subtitle = null, string? description = null, string? icon = null) =>
        new("App", subtitle, description, icon, null, AppCategory.Unknown, []);

    private static Func<long, bool> Publishable(params long[] ids) => id => ids.Contains(id);

    [Fact]
    public void A_filling_source_is_recorded_per_field()
    {
        var stored = Filled with { Description = null, DescriptionSourceId = null, IconUrl = null, IconSourceId = null };

        var d = DisplayPrecedence.Decide(stored, true, false, Offer(description: "Filler description", icon: "https://img.example.com/filler.png"),
            Filler, true, false);

        Assert.Equal(DisplayMode.Fill, d.Mode);
        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void The_provider_drops_on_refresh_a_value_filled_by_a_source_that_is_no_longer_publishable()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(), Provider, true, false, supplierPublishable: Publishable());

        Assert.Equal(DisplayMode.Replace, d.Mode);
        Assert.True(d.KeepOld);
        Assert.Null(d.Display.Description);
        Assert.Null(d.Display.IconUrl);
        Assert.Null(d.Display.DescriptionSourceId);
        Assert.Null(d.Display.IconSourceId);
    }

    [Fact]
    public void The_provider_keeps_on_refresh_a_value_filled_by_a_source_that_is_still_publishable()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(), Provider, true, false, supplierPublishable: Publishable(Filler));

        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void A_stale_filled_value_is_cleared_even_by_a_source_that_may_change_nothing()
    {
        // Third is not publishable and the provider is: None. The blocked filler's values still go.
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(description: "Third description"), Third, false, false,
            supplierPublishable: Publishable());

        Assert.Equal(DisplayMode.None, d.Mode);
        Assert.Equal(Filled with { Description = null, DescriptionSourceId = null, IconUrl = null, IconSourceId = null }, d.Display);
    }

    [Fact]
    public void Another_publishable_source_fills_the_gap_a_stale_value_leaves()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(description: "Third description"), Third, true, false,
            supplierPublishable: Publishable());

        Assert.Equal(DisplayMode.Fill, d.Mode);
        Assert.Equal(("Third description", Third), (d.Display.Description, d.Display.DescriptionSourceId));
        Assert.Equal((null, null), (d.Display.IconUrl, d.Display.IconSourceId));
    }

    [Fact]
    public void A_filler_refreshes_and_drops_its_own_values()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(description: "Corrected description"), Filler, true, false,
            supplierPublishable: Publishable(Filler));

        Assert.Equal(DisplayMode.Fill, d.Mode);
        Assert.Equal(("Corrected description", Filler), (d.Display.Description, d.Display.DescriptionSourceId));
        // It no longer states an icon: the icon it supplied goes.
        Assert.Equal((null, null), (d.Display.IconUrl, d.Display.IconSourceId));
    }

    [Fact]
    public void A_filled_value_of_a_publishable_filler_is_never_overwritten_by_another_filler()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(description: "Third description"), Third, true, false,
            supplierPublishable: Publishable(Filler));

        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void When_the_provider_is_approved_its_refresh_drops_what_an_unpublishable_source_filled()
    {
        // Both were unpublishable when the filler filled; now the provider is publishable, the filler is not.
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(), Provider, true, false, supplierPublishable: Publishable());

        Assert.Null(d.Display.Description);
        Assert.Null(d.Display.IconUrl);
    }

    [Fact]
    public void While_nothing_is_published_unpublishable_fills_stay_so_two_unpublishable_sources_do_not_flip_them()
    {
        var d = DisplayPrecedence.Decide(Filled, false, false, Offer(), Provider, false, false, supplierPublishable: Publishable());

        Assert.Equal(DisplayMode.Replace, d.Mode);
        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void A_kept_value_of_the_replaced_provider_is_attributed_to_it()
    {
        var stored = new AppDisplay("App", "Provider sub", null, null, null, AppCategory.Games, false, Provider);

        // A publisher-verified source takes over from a publishable provider and keeps its old values.
        var d = DisplayPrecedence.Decide(stored, true, false, Offer(), Third, true, true, supplierPublishable: Publishable());

        Assert.Equal(DisplayMode.Replace, d.Mode);
        Assert.Equal(Third, d.Display.DisplaySourceId);
        Assert.Equal(("Provider sub", Provider), (d.Display.Subtitle, d.Display.SubtitleSourceId));
    }

    [Fact]
    public void A_value_of_the_provider_stays_unattributed()
    {
        var stored = new AppDisplay("App", "Provider sub", null, null, null, AppCategory.Games, false, Provider);

        var d = DisplayPrecedence.Decide(stored, true, false, Offer(subtitle: "New sub"), Provider, true, false);

        Assert.Equal(("New sub", (long?)null), (d.Display.Subtitle, d.Display.SubtitleSourceId));
        // Seen again unchanged: nothing to write.
        Assert.Equal(d.Display, DisplayPrecedence.Decide(d.Display, true, false, Offer(subtitle: "New sub"), Provider, true, false).Display);
    }

    [Fact]
    public void Field_suppliers_are_the_other_sources_of_stored_values()
    {
        Assert.Equal([Filler], DisplayPrecedence.FieldSuppliers(Filled, Provider));
        Assert.Empty(DisplayPrecedence.FieldSuppliers(Filled, Filler));
        Assert.Empty(DisplayPrecedence.FieldSuppliers(Filled with { Description = null, IconUrl = null }, Provider));
        Assert.Equal([Filler, Third],
            DisplayPrecedence.FieldSuppliers(Filled with { Subtitle = "s", SubtitleSourceId = Third }, Provider));
    }
}
