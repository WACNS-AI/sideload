using System.Globalization;
using System.Text.Json;
using IPAHub.Application.Normalization;
using IPAHub.Domain;

namespace IPAHub.Application.Publication.Exporters;

/// <summary>
/// AltStore source format v2 (versions array; https://faq.altstore.io/developers/make-a-source). It is the base of the
/// SideStore, Feather, KSign and LiveContainer exports, which differ only in the hooks below (see docs/compatibility.md).
/// AltStore requires bundle identifiers to be unique within a source, so when several variants share a bundle ID only
/// one is kept here (<see cref="Select"/>): the official one, otherwise the highest version; the others remain in formats that allow duplicates.
/// AltStore decodes <c>iconURL</c> on every app and <c>date</c> on every version as required keys, and one app that
/// fails to decode fails the whole source, so this format always writes both (<see cref="RequireIcon"/> and
/// <see cref="RequireVersionDates"/>); formats whose decoders tolerate them override those hooks.
/// Real-device compatibility is not verified by this code (spec §11).
/// </summary>
public class AltStoreExporter : ICatalogExporter, ISourceUrlExporter, ICountingCatalogExporter, IShapedCatalogExporter
{
    public virtual string Key => "altstore";
    public virtual string AdapterVersion => "altstore-export/3";

    public ExportDocumentShape Shape => ExportDocumentShape.SourceWithApps;

    protected virtual bool UniqueBundleIds => true;

    /// <summary>
    /// True: the client fails the whole source when a version has no <c>date</c> (AltStore, SideStore), so every version
    /// carries one. The date rule: the upstream release date; when that is unknown, the date the catalog first saw the
    /// build (<see cref="ExportVersion.FirstSeenAt"/>, which is never earlier than the real release); when neither is
    /// known the version is left out, and a listing with no such version is left out of this format. No other date is
    /// ever written. False: <c>date</c> is the release date and is omitted when that is unknown.
    /// </summary>
    protected virtual bool RequireVersionDates => true;

    /// <summary>True: the client fails the whole source when an app has no <c>iconURL</c>, so an app without an icon
    /// gets the repository icon when one is configured, otherwise the generic app placeholder served by the host
    /// (<see cref="ExportJson.PlaceholderIconUrl"/>). The listing is never left out for a missing icon. False: the field
    /// is omitted when the icon is unknown.</summary>
    protected virtual bool RequireIcon => true;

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
        if (ExportJson.RepositoryIcon(identity, apps) is { } icon) w.WriteString("iconURL", icon);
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
            // Hand finished listings to the output as they are written: a whole edition can be hundreds of megabytes.
            ExportJson.FlushIfLarge(w);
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
            if (RequireVersionDates && a.Versions.Any(v => v.KnownDate is null))
            {
                var dated = a.Versions.Where(v => v.KnownDate is not null).ToList();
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
        // Keep, per bundle ID, the most official listing (a fork or mod never replaces the publisher's app because it was
        // built later), then a build its source does not call beta, then a version number over a bare tag ("nightly",
        // "test9", which has no order against one), then the highest version and build, then the newest date; ids for
        // determinism. Preserve input order.
        var keep = apps
            .GroupBy(a => BundleIdentifier.Canonical(a.BundleId))
            .Select(g => g.OrderBy(a => a.OfficialRank)
                .ThenBy(a => VariantChannels.FromKey(a.VariantKey) == VariantChannels.Beta).ThenBy(a => !StartsWithNumber(a.Latest.Version))
                .ThenByDescending(a => a.Latest.Version, VersionOrdering.Instance).ThenByDescending(a => a.Latest.Build, VersionOrdering.Instance)
                .ThenByDescending(a => VersionDate(a.Latest) ?? a.UpdatedAt).ThenBy(a => a.ApplicationId).ThenBy(a => a.VariantId).First())
            .Select(a => (a.ApplicationId, a.VariantId))
            .ToHashSet();
        return apps.Where(a => keep.Contains((a.ApplicationId, a.VariantId)));
    }

    private static bool StartsWithNumber(string version)
    {
        var v = version.AsSpan().Trim();
        if (v.Length > 1 && (v[0] is 'v' or 'V')) v = v[1..];
        return v.Length > 0 && char.IsAsciiDigit(v[0]);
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
            if (VersionDate(v) is { } d) w.WriteString("date", ExportJson.Date(d));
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
        if (VersionDate(latest) is { } ld) w.WriteString("versionDate", ExportJson.Date(ld));
        WriteLatestExtras(w, latest);
        w.WriteString("downloadURL", latest.DownloadUrl);
        WriteSize(w, latest.SizeBytes);
        w.WritePropertyName("appPermissions");
        w.WriteStartObject();
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>The <c>date</c> written for a version under <see cref="RequireVersionDates"/>, or null to omit it.</summary>
    protected DateTimeOffset? VersionDate(ExportVersion v) => RequireVersionDates ? v.KnownDate : v.ReleaseDate;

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

    /// <summary>
    /// Name shown in installers: the app name, plus in parentheses what the variant label adds to it, so distinct mods
    /// are distinguishable without doubling the name. Ingestion labels a variant with its own name ("Delta") or its name
    /// and hint ("Delta – beta"): the first adds nothing ("Delta"), the second adds its hint ("Delta (beta)"). Only a
    /// label that is the name itself (ignoring case and surrounding or repeated whitespace) adds
    /// nothing: symbols are part of a mod's name, so "YouTube++" stays "YouTube (YouTube++)" and is never shown as the
    /// stock "YouTube". The name is dropped from the label only when a separator or bracket follows it, and a hint made
    /// only of symbols keeps the label whole. A label that does not start with the app name (a mod listed under another
    /// name, or under a merge target) is appended whole ("YouTube (uYou+)").
    /// </summary>
    public static string DisplayName(ExportApp app)
    {
        var label = Comparable(app.VariantLabel);
        if (label.Length == 0 || app.VariantKey == "default") return app.Name;
        var name = Comparable(app.Name);
        if (string.Equals(label, name, StringComparison.OrdinalIgnoreCase)) return app.Name;

        if (name.Length > 0 && label.Length > name.Length && label.StartsWith(name, StringComparison.OrdinalIgnoreCase)
            && (LabelSeparators.Contains(label[name.Length]) || label[name.Length] is '(' or '['))
        {
            // "Delta – beta" → "beta": drop the name and the separator between them.
            var rest = label[name.Length..].TrimStart(LabelSeparators).Trim();
            if (rest.Length >= 2 && ((rest[0] == '(' && rest[^1] == ')' && rest.Count(c => c is '(' or ')') == 2)
                                     || (rest[0] == '[' && rest[^1] == ']' && rest.Count(c => c is '[' or ']') == 2)))
                rest = rest[1..^1].Trim();
            // "Delta –" or "Delta ()": a dangling separator or empty brackets add nothing.
            if (rest.Trim(EmptyHint).Length == 0) return app.Name;
            // "YouTube - ++": a hint of symbols alone means nothing without the name, so the label is kept whole.
            return rest.Any(char.IsLetterOrDigit) ? $"{app.Name} ({rest})" : $"{app.Name} ({label})";
        }

        return $"{app.Name} ({label})";
    }

    /// <summary>The text in a comparable form: trimmed, whitespace runs collapsed to one space. Case is kept;
    /// comparisons ignore it.</summary>
    private static string Comparable(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var sb = new System.Text.StringBuilder(value.Length);
        var space = false;
        foreach (var ch in value)
        {
            if (char.IsWhiteSpace(ch))
            {
                space = sb.Length > 0;
                continue;
            }

            if (space) sb.Append(' ');
            space = false;
            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static readonly char[] LabelSeparators = [' ', '\u2013', '\u2014', '-', ':', '|', '/', ',', '.', '\u00b7'];

    private static readonly char[] EmptyHint = [.. LabelSeparators, '(', ')', '[', ']'];

    /// <summary>Bytes a <see cref="Utf8JsonWriter"/> may hold before <see cref="FlushIfLarge"/> hands them to the output.</summary>
    public const int FlushThreshold = 64 * 1024;

    /// <summary>
    /// Writes what <paramref name="w"/> has buffered to its output once it holds <see cref="FlushThreshold"/> bytes or
    /// more. A writer over a stream otherwise keeps the whole document in one growing in-memory buffer until it is
    /// disposed, and hands it over in a single write. Call between entries.
    /// </summary>
    public static void FlushIfLarge(Utf8JsonWriter w)
    {
        if (w.BytesPending >= FlushThreshold) w.Flush();
    }

    /// <summary>URL of the static file an exporter key is published as: {base}/repo.{key}.json.</summary>
    public static string SourceUrl(RepositoryIdentity identity, string key) => identity.BaseUrl.TrimEnd('/') + "/repo." + key + ".json";

    /// <summary>The icon of the repository itself: the configured one, otherwise the Sideload logo
    /// (<see cref="LogoIconPath"/>). With <see cref="RepositoryIdentity.IconFromListings"/> (one source's private feed) it
    /// is that of the first listing by name that has an icon instead (by name, so that an app update does not change the
    /// feed's icon), and null when none has. It never stands in for a listing's
    /// own missing icon.</summary>
    public static string? RepositoryIcon(RepositoryIdentity identity, IReadOnlyList<ExportApp> apps)
    {
        if (!string.IsNullOrEmpty(identity.IconUrl)) return identity.IconUrl;
        return identity.IconFromListings
            ? apps.Where(a => !string.IsNullOrEmpty(a.IconUrl)).OrderBy(a => a.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(a => a.ApplicationId).ThenBy(a => a.VariantId).FirstOrDefault()?.IconUrl
            : identity.BaseUrl.TrimEnd('/') + LogoIconPath;
    }

    /// <summary>Site path of the Sideload logo as a square 512x512 PNG (the host's wwwroot): installers do not show the
    /// site's SVG logo reliably, and they round the corners themselves.</summary>
    public const string LogoIconPath = "/img/logo-512.png";

    /// <summary>Site path of the generic app icon placeholder (a plain 128x128 PNG in the host's wwwroot). It marks an
    /// unknown icon; it is not the app's icon.</summary>
    public const string PlaceholderIconPath = "/img/app-placeholder.png";

    /// <summary>Absolute URL of the placeholder icon under the repository's base URL, for formats whose clients reject
    /// an app without <c>iconURL</c>.</summary>
    public static string PlaceholderIconUrl(RepositoryIdentity identity) => identity.BaseUrl.TrimEnd('/') + PlaceholderIconPath;
}
