using System.Globalization;
using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// AltStore source format v2 (versions array). Read by AltStore Classic, SideStore, Feather and LiveContainer.
/// AltStore requires bundle identifiers to be unique within a source, so when several variants share a bundle ID only
/// the most recently updated one is kept here; the others remain in formats that allow duplicates.
/// Real-device compatibility is not verified by this code (spec §11).
/// </summary>
public class AltStoreExporter : ICatalogExporter
{
    public virtual string Key => "altstore";
    public virtual string AdapterVersion => "altstore-export/1";

    protected virtual bool UniqueBundleIds => true;

    public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot)
    {
        using var w = new Utf8JsonWriter(output, ExportJson.WriterOptions);
        w.WriteStartObject();
        w.WriteString("name", identity.Name);
        w.WriteString("identifier", identity.Identifier);
        if (identity.Description is not null) w.WriteString("subtitle", identity.Description);
        if (identity.Description is not null) w.WriteString("description", identity.Description);
        if (identity.IconUrl is not null) w.WriteString("iconURL", identity.IconUrl);
        if (identity.Website is not null) w.WriteString("website", identity.Website);
        w.WriteString("tintColor", identity.TintColor);
        w.WriteString("sourceURL", identity.BaseUrl.TrimEnd('/') + "/repo." + Key + ".json");

        w.WritePropertyName("apps");
        w.WriteStartArray();
        foreach (var app in Select(apps)) WriteApp(w, app);
        w.WriteEndArray();

        w.WritePropertyName("news");
        w.WriteStartArray();
        w.WriteEndArray();
        w.WriteEndObject();
    }

    protected IEnumerable<ExportApp> Select(IReadOnlyList<ExportApp> apps)
    {
        if (!UniqueBundleIds) return apps;
        // Keep, per bundle ID, the listing updated most recently; tie-break by ids for determinism. Preserve input order.
        var keep = apps
            .GroupBy(a => BundleIdentifier.Canonical(a.BundleId))
            .Select(g => g.OrderByDescending(a => a.Latest.ReleaseDate ?? a.UpdatedAt).ThenBy(a => a.ApplicationId).ThenBy(a => a.VariantId).First())
            .Select(a => (a.ApplicationId, a.VariantId))
            .ToHashSet();
        return apps.Where(a => keep.Contains((a.ApplicationId, a.VariantId)));
    }

    protected virtual void WriteApp(Utf8JsonWriter w, ExportApp app)
    {
        w.WriteStartObject();
        w.WriteString("name", ExportJson.DisplayName(app));
        w.WriteString("bundleIdentifier", app.BundleId);
        w.WriteString("developerName", app.Developer ?? "Unknown");
        if (app.Subtitle is not null) w.WriteString("subtitle", app.Subtitle);
        w.WriteString("localizedDescription", app.Description ?? app.Name);
        if (app.IconUrl is not null) w.WriteString("iconURL", app.IconUrl);
        w.WriteString("category", AltStoreCategory(app.Category));
        if (app.Screenshots.Count > 0)
        {
            w.WritePropertyName("screenshots");
            w.WriteStartArray();
            foreach (var s in app.Screenshots) w.WriteStringValue(s);
            w.WriteEndArray();
        }

        w.WritePropertyName("versions");
        w.WriteStartArray();
        foreach (var v in app.Versions)
        {
            w.WriteStartObject();
            w.WriteString("version", v.Version);
            if (v.Build is not null) w.WriteString("buildVersion", v.Build);
            if (v.ReleaseDate is { } d) w.WriteString("date", ExportJson.Date(d));
            if (v.Changelog is not null) w.WriteString("localizedDescription", v.Changelog);
            w.WriteString("downloadURL", v.DownloadUrl);
            // AltStore requires size; 0 means unknown to most clients, and we never invent a value.
            w.WriteNumber("size", v.SizeBytes ?? 0);
            if (v.MinOS is not null) w.WriteString("minOSVersion", v.MinOS);
            if (v.Sha256 is not null) w.WriteString("sha256", v.Sha256);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        // Legacy flat fields for older clients, from the latest version.
        var latest = app.Latest;
        w.WriteString("version", latest.Version);
        if (latest.ReleaseDate is { } ld) w.WriteString("versionDate", ExportJson.Date(ld));
        w.WriteString("downloadURL", latest.DownloadUrl);
        w.WriteNumber("size", latest.SizeBytes ?? 0);
        w.WritePropertyName("appPermissions");
        w.WriteStartObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    protected static string AltStoreCategory(AppCategory c) => c switch
    {
        AppCategory.Games => "games",
        AppCategory.Utilities => "utilities",
        AppCategory.DeveloperTools => "developer",
        AppCategory.Emulators => "games",
        AppCategory.Apps => "other",
        _ => "other",
    };
}

public static class ExportJson
{
    public static readonly JsonWriterOptions WriterOptions = new()
    {
        Indented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        SkipValidation = false,
    };

    public static string Date(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static string DateOnly(DateTimeOffset d) => d.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>Name shown in installers: the variant label is appended so distinct mods are distinguishable.</summary>
    public static string DisplayName(ExportApp app) =>
        string.IsNullOrEmpty(app.VariantLabel) || app.VariantKey == "default" ? app.Name : $"{app.Name} ({app.VariantLabel})";
}
