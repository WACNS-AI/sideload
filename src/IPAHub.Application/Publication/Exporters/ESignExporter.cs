using System.Globalization;
using System.Text.Json;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// ESign-style source. ESign publishes no format specification; this follows the fields common to the community
/// sample sources listed in docs/compatibility.md: <c>name</c>, <c>identifier</c>, <c>sourceURL</c>,
/// <c>sourceicon</c>, <c>message</c>, <c>payURL</c>, <c>unlockURL</c> and a flat <c>apps</c> array where each entry is
/// one build (<c>name</c>, <c>bundleIdentifier</c>, <c>version</c>, <c>versionDate</c>, <c>versionDescription</c>,
/// <c>localizedDescription</c>, <c>downloadURL</c>, <c>iconURL</c>, <c>size</c> as a string of bytes). Fields whose
/// meaning is not documented anywhere (<c>type</c>, <c>lock</c>, <c>isLanZouCloud</c>) are not written. One entry per
/// listing (its latest build); the samples repeat bundle IDs, so every variant is kept. Unknown size, date or icon are
/// omitted, never invented. See docs/compatibility.md. Not tested on devices.
/// </summary>
public sealed class ESignExporter : ICatalogExporter, ISourceUrlExporter, IShapedCatalogExporter
{
    public string Key => "esign";
    public string AdapterVersion => "esign-export/3";

    public ExportDocumentShape Shape => ExportDocumentShape.SourceWithApps;

    public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot) =>
        Write(output, apps, identity, snapshot, ExportJson.SourceUrl(identity, Key));

    public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot, string sourceUrl)
    {
        using var w = new Utf8JsonWriter(output, ExportJson.WriterOptions);
        w.WriteStartObject();
        w.WriteString("name", identity.Name);
        w.WriteString("identifier", identity.Identifier);
        w.WriteString("sourceURL", sourceUrl);
        if (ExportJson.RepositoryIcon(identity, apps) is { } icon) w.WriteString("sourceicon", icon);
        if (identity.Description is not null) w.WriteString("message", identity.Description);
        // Present (empty) in every observed sample; empty means no payment or unlock page.
        w.WriteString("payURL", "");
        w.WriteString("unlockURL", "");

        w.WritePropertyName("apps");
        w.WriteStartArray();
        foreach (var app in apps)
        {
            WriteApp(w, app);
            ExportJson.FlushIfLarge(w);
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    private static void WriteApp(Utf8JsonWriter w, ExportApp app)
    {
        var latest = app.Latest;
        w.WriteStartObject();
        w.WriteString("name", ExportJson.DisplayName(app));
        w.WriteString("bundleIdentifier", app.BundleId);
        w.WriteString("version", latest.Version);
        if (latest.ReleaseDate is { } d) w.WriteString("versionDate", ExportJson.DateOnly(d));
        if (latest.Changelog is not null) w.WriteString("versionDescription", latest.Changelog);
        if (app.Subtitle is not null) w.WriteString("subtitle", app.Subtitle);
        if (app.Description is not null) w.WriteString("localizedDescription", app.Description);
        w.WriteString("downloadURL", latest.DownloadUrl);
        if (app.IconUrl is not null) w.WriteString("iconURL", app.IconUrl);
        if (latest.SizeBytes is { } size) w.WriteString("size", size.ToString(CultureInfo.InvariantCulture));
        w.WriteEndObject();
    }
}
