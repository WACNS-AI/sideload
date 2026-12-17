using System.Globalization;
using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// AltStore source format v2 (versions array; https://faq.altstore.io/developers/make-a-source). It is the base of the
/// SideStore, Feather, KSign and LiveContainer exports, which differ only in the hooks below (see docs/compatibility.md).
/// AltStore requires bundle identifiers to be unique within a source, so when several variants share a bundle ID only
/// the most recently updated one is kept here; the others remain in formats that allow duplicates.
/// Real-device compatibility is not verified by this code (spec §11).
/// </summary>
public class AltStoreExporter : ICatalogExporter, ISourceUrlExporter, ICountingCatalogExporter, IShapedCatalogExporter
{
    public virtual string Key => "altstore";
    public virtual string AdapterVersion => "altstore-export/1";

    public ExportDocumentShape Shape => ExportDocumentShape.SourceWithApps;

    protected virtual bool UniqueBundleIds => true;

    /// <summary>The client fails the whole source when a version has no <c>date</c>: undated versions are left out, and
    /// a listing with no dated version is left out of this format. Dates are never invented.</summary>
    protected virtual bool RequireVersionDates => false;

    /// <summary>The client fails the whole source when an app has no <c>iconURL</c>: the repository icon is used as a
    /// placeholder when configured, otherwise the generic app placeholder served by the host
    /// (<see cref="ExportJson.PlaceholderIconUrl"/>). The listing is never left out for a missing icon.</summary>
    protected virtual bool RequireIcon => false;

    /// <summary>True: an unknown size is written as 0 (the client requires the field; 0 is not a plausible real size).
    /// False: the field is omitted when the size is unknown.</summary>
    protected virtual bool UnknownSizeAsZero => true;

    public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot) =>
        WriteSource(output, apps, identity, ExportJson.SourceUrl(identity, Key));

    public void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot, string sourceUrl) =>
        WriteSource(output, apps, identity, sourceUrl);

    /// <summary>Writes the file and returns how many listings it holds (after <see cref="Prepare"/> and
    /// <see cref="Select"/> dropped what this format cannot carry: duplicate bundle IDs and, where dates are required,
    /// listings with no dated version; a missing icon never drops a listing). <paramref name="sourceUrl"/> defaults to
    /// the format's own static file.</summary>
    public int WriteCounted(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot, string? sourceUrl = null) =>
        WriteSource(output, apps, identity, sourceUrl ?? ExportJson.SourceUrl(identity, Key));

    private int WriteSource(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, string sourceUrl)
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
        w.WriteString("sourceURL", sourceUrl);

        w.WritePropertyName("apps");
        w.WriteStartArray();
        var written = 0;
        foreach (var app in Select(Prepare(apps, identity)))
        {
            WriteApp(w, app);
            written++;
        }

        w.WriteEndArray();

        w.WritePropertyName("news");
        w.WriteStartArray();
        w.WriteEndArray();
        w.WriteEndObject();
        return written;
    }

    /// <summary>Applies <see cref="RequireVersionDates"/> and <see cref="RequireIcon"/>. Order is preserved.</summary>
    protected IReadOnlyList<ExportApp> Prepare(IReadOnlyList<ExportApp> apps, RepositoryIdentity identity)
    {
        if (!RequireVersionDates && !RequireIcon) return apps;
        var list = new List<ExportApp>(apps.Count);
        foreach (var app in apps)
        {
            var a = app;
            if (RequireVersionDates && a.Versions.Any(v => v.ReleaseDate is null))
            {
                var dated = a.Versions.Where(v => v.ReleaseDate is not null).ToList();
                if (dated.Count == 0) continue;
                a = a with { Versions = dated };
            }

            if (RequireIcon && string.IsNullOrEmpty(a.IconUrl))
                a = a with { IconUrl = string.IsNullOrEmpty(identity.IconUrl) ? ExportJson.PlaceholderIconUrl(identity) : identity.IconUrl };

            list.Add(a);
        }

        return list;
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

        WriteAppExtras(w, app);

        w.WritePropertyName("versions");
        w.WriteStartArray();
        foreach (var v in app.Versions)
        {
            w.WriteStartObject();
            w.WriteString("version", v.Version);
            if (v.Build is not null) w.WriteString("buildVersion", v.Build);
            WriteVersionExtras(w, v);
            if (v.ReleaseDate is { } d) w.WriteString("date", ExportJson.Date(d));
            if (v.Changelog is not null) w.WriteString("localizedDescription", v.Changelog);
            w.WriteString("downloadURL", v.DownloadUrl);
            // AltStore requires size; 0 means unknown to most clients, and we never invent a value.
            WriteSize(w, v.SizeBytes);
            if (v.MinOS is not null) w.WriteString("minOSVersion", v.MinOS);
            if (v.Sha256 is not null) w.WriteString("sha256", v.Sha256);
            w.WriteEndObject();
        }

        w.WriteEndArray();

        // Legacy flat fields for older clients, from the latest version.
        var latest = app.Latest;
        w.WriteString("version", latest.Version);
        if (latest.ReleaseDate is { } ld) w.WriteString("versionDate", ExportJson.Date(ld));
        WriteLatestExtras(w, latest);
        w.WriteString("downloadURL", latest.DownloadUrl);
        WriteSize(w, latest.SizeBytes);
        w.WritePropertyName("appPermissions");
        w.WriteStartObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private void WriteSize(Utf8JsonWriter w, long? size)
    {
        if (size is { } s) w.WriteNumber("size", s);
        else if (UnknownSizeAsZero) w.WriteNumber("size", 0);
    }

    /// <summary>Extra app-level fields, written after <c>screenshots</c>.</summary>
    protected virtual void WriteAppExtras(Utf8JsonWriter w, ExportApp app)
    {
    }

    /// <summary>Extra fields inside each <c>versions[]</c> entry, written after <c>buildVersion</c>.</summary>
    protected virtual void WriteVersionExtras(Utf8JsonWriter w, ExportVersion version)
    {
    }

    /// <summary>Extra legacy flat fields from the latest version, written after <c>versionDate</c>.</summary>
    protected virtual void WriteLatestExtras(Utf8JsonWriter w, ExportVersion latest)
    {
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

/// <summary>
/// An exporter whose document names the URL it is served from (AltStore's <c>sourceURL</c>, ESign's <c>sourceURL</c>).
/// The custom repository builder uses this to write the custom URL instead of the static file's URL.
/// </summary>
public interface ISourceUrlExporter : ICatalogExporter
{
    void Write(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot, string sourceUrl);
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

    /// <summary>URL of the static file an exporter key is published as: {base}/repo.{key}.json.</summary>
    public static string SourceUrl(RepositoryIdentity identity, string key) => identity.BaseUrl.TrimEnd('/') + "/repo." + key + ".json";

    /// <summary>Site path of the generic app icon placeholder (a plain 128x128 PNG in the host's wwwroot). It marks an
    /// unknown icon; it is not the app's icon.</summary>
    public const string PlaceholderIconPath = "/img/app-placeholder.png";

    /// <summary>Absolute URL of the placeholder icon under the repository's base URL, for formats whose clients reject
    /// an app without <c>iconURL</c>.</summary>
    public static string PlaceholderIconUrl(RepositoryIdentity identity) => identity.BaseUrl.TrimEnd('/') + PlaceholderIconPath;
}
