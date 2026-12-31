using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// Scarlet source: a <c>META</c> object (<c>repoName</c>, <c>repoIcon</c>) followed by one array per section, following
/// the sample repositories in the Scarlet author's repository (DebianArch64/Scarlet repo.json and scarlet.json). Only
/// section names seen there are used: Games, Emulators, Tweaked (modified variants of other categories) and Other.
/// Items carry <c>name</c>, <c>version</c>, <c>down</c>, <c>category</c>, <c>bundleID</c> and, when known, <c>icon</c>,
/// <c>dev</c>, <c>description</c>, <c>changelog</c> and <c>screenshots</c>. The format has no size or date fields and
/// holds one build per item (the latest). The samples repeat bundle IDs, so every variant is kept.
/// See docs/compatibility.md. Not tested on devices.
/// </summary>
public sealed class ScarletExporter : ICatalogExporter, IShapedCatalogExporter
{
    public string Key => "scarlet";
    public string AdapterVersion => "scarlet-export/3";

    /// <summary>Section order in the document.</summary>
    public static readonly IReadOnlyList<string> Sections = ["Games", "Emulators", "Tweaked", "Other"];

    /// <summary>A <c>META</c> object and one array per non-empty section; every item is one listing.</summary>
    public ExportDocumentShape Shape { get; } = new(new Dictionary<string, JsonValueKind>(StringComparer.Ordinal) { ["META"] = JsonValueKind.Object },
        Sections, EntryArraysRequired: false);

    public static string SectionOf(ExportApp app) => app.Category switch
    {
        AppCategory.Games => "Games",
        AppCategory.Emulators => "Emulators",
        _ when app.Modification == ModificationType.Modified => "Tweaked",
        _ => "Other",
    };

    /// <summary>Per-item category label (free text in the samples, e.g. "Tweaked Apps").</summary>
    public static string CategoryLabel(AppCategory c) => c switch
    {
        AppCategory.Games => "Games",
        AppCategory.Emulators => "Emulators",
        AppCategory.Apps => "Apps",
        AppCategory.Utilities => "Utilities",
        AppCategory.DeveloperTools => "Developer Tools",
        _ => "Other",
    };

    public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot)
    {
        using var w = new Utf8JsonWriter(output, ExportJson.WriterOptions);
        w.WriteStartObject();
        w.WritePropertyName("META");
        w.WriteStartObject();
        w.WriteString("repoName", identity.Name);
        if (ExportJson.RepositoryIcon(identity, apps) is { } icon) w.WriteString("repoIcon", icon);
        w.WriteEndObject();

        var bySection = apps.ToLookup(SectionOf);
        foreach (var section in Sections)
        {
            if (!bySection.Contains(section)) continue;
            w.WritePropertyName(section);
            w.WriteStartArray();
            foreach (var app in bySection[section])
            {
                WriteItem(w, app);
                ExportJson.FlushIfLarge(w);
            }
            w.WriteEndArray();
        }

        w.WriteEndObject();
    }

    private static void WriteItem(Utf8JsonWriter w, ExportApp app)
    {
        var latest = app.Latest;
        w.WriteStartObject();
        w.WriteString("name", ExportJson.DisplayName(app));
        w.WriteString("version", latest.Version);
        w.WriteString("down", latest.DownloadUrl);
        w.WriteString("category", CategoryLabel(app.Category));
        w.WriteString("bundleID", app.BundleId);
        if (app.IconUrl is not null) w.WriteString("icon", app.IconUrl);
        if (app.Developer is not null) w.WriteString("dev", app.Developer);
        if (app.Description is not null) w.WriteString("description", app.Description);
        if (latest.Changelog is not null) w.WriteString("changelog", latest.Changelog);
        if (app.Screenshots.Count > 0)
        {
            w.WritePropertyName("screenshots");
            w.WriteStartArray();
            foreach (var s in app.Screenshots) w.WriteStringValue(s);
            w.WriteEndArray();
        }

        w.WriteEndObject();
    }
}
