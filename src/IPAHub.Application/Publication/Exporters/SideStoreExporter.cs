namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// SideStore (AltStore fork; also the source reader of LiveContainer+SideStore). Same document as AltStore, with the
/// stricter decoding SideStore applies (SideStore/SideStore StoreApp.swift and AppVersion.swift): every version needs a
/// <c>date</c> and every app an <c>iconURL</c>, otherwise the whole source fails to load. A version's date is its
/// release date, else the date the catalog first saw it; a version with neither is left out rather than given an
/// invented date. Apps without an icon get the repository icon, or the generic placeholder icon when no repository
/// icon is configured (the AltStore rules, <see cref="AltStoreExporter.RequireVersionDates"/>). SideStore
/// drops duplicate bundle IDs after the first, so the AltStore unique-bundle-ID rule applies.
/// See docs/compatibility.md. Not tested on devices.
/// </summary>
public sealed class SideStoreExporter : AltStoreExporter
{
    public override string Key => "sidestore";
    public override string AdapterVersion => "sidestore-export/2";
    protected override bool UniqueBundleIds => true;
    protected override bool RequireVersionDates => true;
    protected override bool RequireIcon => true;
    protected override bool UnknownSizeAsZero => true;
}
