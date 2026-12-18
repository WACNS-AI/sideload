using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;

namespace IPAHub.UnitTests.CatalogWriterFixes;

/// <summary>Developer and category carry their own source like subtitle, description and icon: a value a source other than
/// the provider filled does not stay published once that source may no longer be published. <see cref="DisplayPrecedence.Withhold"/>
/// is the rule both the writer and <see cref="SourcePublicationSweep"/> apply.</summary>
public sealed class DeveloperCategorySourceTests
{
    private const long Provider = 10;
    private const long Filler = 20;
    private const long Third = 30;
    private const long FillerDeveloper = 77;

    /// <summary>The provider stated no developer and no category; <see cref="Filler"/> filled both.</summary>
    private static readonly AppDisplay Filled = new("App", null, null, null, FillerDeveloper, AppCategory.Games, false, Provider,
        DeveloperSourceId: Filler, CategorySourceId: Filler);

    private static DisplayInput Offer(long? developer = null, AppCategory category = AppCategory.Unknown) =>
        new("App", null, null, null, developer, category, []);

    private static Func<long, bool> Publishable(params long[] ids) => id => ids.Contains(id);

    [Fact]
    public void A_filling_source_is_recorded_for_developer_and_category()
    {
        var stored = Filled with { DeveloperId = null, DeveloperSourceId = null, Category = AppCategory.Unknown, CategorySourceId = null };

        var d = DisplayPrecedence.Decide(stored, true, false, Offer(FillerDeveloper, AppCategory.Games), Filler, true, false);

        Assert.Equal(DisplayMode.Fill, d.Mode);
        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void The_provider_drops_on_refresh_a_developer_and_category_filled_by_a_source_that_is_no_longer_publishable()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(), Provider, true, false, supplierPublishable: Publishable());

        Assert.Equal((DisplayMode.Replace, true), (d.Mode, d.KeepOld));
        Assert.Equal(((long?)null, (long?)null), (d.Display.DeveloperId, d.Display.DeveloperSourceId));
        Assert.Equal((AppCategory.Unknown, (long?)null), (d.Display.Category, d.Display.CategorySourceId));
    }

    [Fact]
    public void The_provider_keeps_a_developer_and_category_filled_by_a_publishable_source()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(), Provider, true, false, supplierPublishable: Publishable(Filler));

        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void The_provider_replaces_filled_values_it_now_states_and_owns_them()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(5, AppCategory.Utilities), Provider, true, false,
            supplierPublishable: Publishable(Filler));

        Assert.Equal((5L, (long?)null), (d.Display.DeveloperId!.Value, d.Display.DeveloperSourceId));
        Assert.Equal((AppCategory.Utilities, (long?)null), (d.Display.Category, d.Display.CategorySourceId));
    }

    [Fact]
    public void A_filler_refreshes_and_drops_its_own_developer_and_category()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(developer: 88), Filler, true, false, supplierPublishable: Publishable(Filler));

        Assert.Equal(DisplayMode.Fill, d.Mode);
        Assert.Equal((88L, (long?)Filler), (d.Display.DeveloperId!.Value, d.Display.DeveloperSourceId));
        Assert.Equal((AppCategory.Unknown, (long?)null), (d.Display.Category, d.Display.CategorySourceId));
    }

    [Fact]
    public void Another_filler_never_overwrites_a_publishable_fillers_developer_or_category()
    {
        var d = DisplayPrecedence.Decide(Filled, true, false, Offer(99, AppCategory.Utilities), Third, true, false,
            supplierPublishable: Publishable(Filler));

        Assert.Equal(Filled, d.Display);
    }

    [Fact]
    public void A_locked_category_is_kept_even_when_its_source_is_no_longer_publishable()
    {
        var locked = Filled with { CategoryLocked = true };

        var d = DisplayPrecedence.Decide(locked, true, false, Offer(category: AppCategory.Utilities), Provider, true, false,
            supplierPublishable: Publishable());

        Assert.Equal((AppCategory.Games, (long?)Filler), (d.Display.Category, d.Display.CategorySourceId));
        Assert.Null(d.Display.DeveloperId);
        Assert.Equal(locked with { DeveloperId = null, DeveloperSourceId = null }, DisplayPrecedence.Withhold(locked, true, Publishable(Provider)));
    }

    [Fact]
    public void A_source_replacing_an_unpublishable_provider_drops_its_category_when_it_states_none()
    {
        var stored = new AppDisplay("App", null, null, null, 3, AppCategory.Games, false, Provider);

        var d = DisplayPrecedence.Decide(stored, false, false, Offer(), Third, true, false);

        Assert.Equal((DisplayMode.Replace, false), (d.Mode, d.KeepOld));
        Assert.Equal((AppCategory.Unknown, (long?)null), (d.Display.Category, d.Display.DeveloperId));
    }

    [Fact]
    public void Withhold_drops_only_values_of_sources_that_are_not_publishable_while_the_display_is_published()
    {
        var stored = Filled with { Subtitle = "Provider sub", Description = "Third description", DescriptionSourceId = Third };

        var kept = DisplayPrecedence.Withhold(stored, true, Publishable(Provider, Third));

        Assert.Equal(stored with { DeveloperId = null, DeveloperSourceId = null, Category = AppCategory.Unknown, CategorySourceId = null }, kept);
        Assert.Equal(stored, DisplayPrecedence.Withhold(stored, true, Publishable(Provider, Filler, Third)));
        // Nothing of an unpublished display is shown: left to the source that takes it over.
        Assert.Equal(stored, DisplayPrecedence.Withhold(stored, false, Publishable()));
    }

    [Fact]
    public void Field_suppliers_include_developer_and_unlocked_category_sources()
    {
        Assert.Equal([Filler], DisplayPrecedence.FieldSuppliers(Filled, Provider));
        Assert.Equal([Filler], DisplayPrecedence.FieldSuppliers(Filled));
        Assert.Equal([Third], DisplayPrecedence.FieldSuppliers(Filled with { DeveloperSourceId = Third, CategoryLocked = true }));
        Assert.Empty(DisplayPrecedence.FieldSuppliers(Filled with { DeveloperId = null, Category = AppCategory.Unknown }));
    }

    [Fact]
    public void Sweep_batches_never_split_a_bundle_id_and_hold_each_application_once()
    {
        var apps = new List<(long Id, string Bundle)> { (3, "b.app"), (1, "a.app"), (2, "B.App"), (4, "c.app"), (1, "a.app") };

        var batches = SourcePublicationSweep.Batches(apps, 2);

        Assert.Equal([[(1L, "a.app")], [(2L, "B.App"), (3L, "b.app")], [(4L, "c.app")]], batches.Select(b => b.ToList()).ToList());
        Assert.Empty(SourcePublicationSweep.Batches([], 10));
    }
}
