using System.Text.Json;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// LiveContainer's built-in source browser (LiveContainer/LiveContainer LCAltStoreSourcesView.swift) reads a subset of
/// the AltStore format: screenshots only from <c>screenshotURLs</c>, the build number from <c>buildNumber</c>, and an
/// optional numeric <c>size</c>. Everything there is optional except a version string and download URL, so unknown
/// icons, release dates and sizes are omitted rather than filled in. This export is the AltStore document plus those
/// two keys.
/// Apps get their own identifiers there, so duplicate bundle IDs are kept. LiveContainer+SideStore users adding the
/// source inside SideStore should use repo.sidestore.json. See docs/compatibility.md. Not tested on devices.
/// </summary>
public sealed class LiveContainerExporter : AltStoreExporter
{
    public override string Key => "livecontainer";
    public override string AdapterVersion => "livecontainer-export/2";
    protected override bool UniqueBundleIds => false;
    protected override bool UnknownSizeAsZero => false;
    protected override bool RequireVersionDates => false;
    protected override bool RequireIcon => false;

    protected override void WriteAppExtras(Utf8JsonWriter w, ExportApp app)
    {
        if (app.Screenshots.Count == 0) return;
        w.WritePropertyName("screenshotURLs");
        w.WriteStartArray();
        foreach (var s in app.Screenshots) w.WriteStringValue(s);
        w.WriteEndArray();
    }

    protected override void WriteVersionExtras(Utf8JsonWriter w, ExportVersion version)
    {
        if (version.Build is not null) w.WriteString("buildNumber", version.Build);
    }
}
