using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>
/// Per-source settings an adapter may need when the upstream document does not carry them (GitHub and GitLab release lists have
/// no bundle ID or app name). Built from the source's <c>SettingsJson</c> column plus the source's own name and URL.
/// Every value is optional; adapters that need one fail with <see cref="SourceFormatException"/> when it is missing.
/// </summary>
public sealed record AdapterContext
{
    /// <summary>The source's registered name (admin-entered), a fallback app name for single-app feeds.</summary>
    public string? SourceName { get; init; }
    public string? SourceUrl { get; init; }

    public string? BundleId { get; init; }
    public string? Name { get; init; }
    public string? Developer { get; init; }
    public string? Subtitle { get; init; }
    public string? Description { get; init; }
    public string? IconUrl { get; init; }
    public string? Category { get; init; }
    /// <summary>An explicit administrator statement about the builds this source publishes. Unknown unless set.</summary>
    public ModificationType Modification { get; init; } = ModificationType.Unknown;
    /// <summary>Whether GitHub prereleases are listed (as a "beta" variant). Default true.</summary>
    public bool IncludePrereleases { get; init; } = true;
    /// <summary>Optional asset-name pattern (<c>*</c> and <c>?</c> wildcards, case-insensitive): the file to prefer when a
    /// release has several of the same app. It decides alone only where the files were not opened (ADR 0017).</summary>
    public string? AssetPattern { get; init; }
    /// <summary>The app of each release file to list, by <see cref="Releases.AppFile.Key"/>, as read from the files
    /// themselves. Null: the files were not opened, and names decide. Never read from the settings.</summary>
    public IReadOnlyDictionary<string, Releases.ListedApp>? Apps { get; init; }

    public static AdapterContext Empty { get; } = new();

    /// <summary>
    /// Reads settings JSON defensively: unknown keys are ignored, wrong types and invalid values become null, and
    /// malformed JSON yields a context with only the source name and URL. Never throws.
    /// Recognised keys (case-insensitive): bundleId | bundleIdentifier, name | appName, developer | developerName,
    /// subtitle, description, iconUrl | iconURL, category, modification | modificationType, includePrereleases,
    /// assetPattern. They may sit at the top level or inside an "adapter" object.
    /// </summary>
    public static AdapterContext FromSettings(string? settingsJson, string? sourceName = null, string? sourceUrl = null)
    {
        var ctx = new AdapterContext
        {
            SourceName = string.IsNullOrWhiteSpace(sourceName) ? null : JsonRead.Cap(sourceName.Trim(), 200),
            SourceUrl = sourceUrl,
        };
        if (string.IsNullOrWhiteSpace(settingsJson) || settingsJson.Length > 1_000_000) return ctx;

        try
        {
            using var doc = JsonDocument.Parse(settingsJson, new JsonDocumentOptions
            {
                MaxDepth = 16,
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ctx;
            if (JsonRead.Prop(root, "adapter") is { ValueKind: JsonValueKind.Object } nested) root = nested;

            var bundle = JsonRead.Str(root, BundleIdentifier.MaxLength, "bundleId", "bundleIdentifier", "bundleID");
            return ctx with
            {
                BundleId = BundleIdentifier.IsValid(bundle) ? bundle : null,
                Name = JsonRead.Str(root, 200, "name", "appName"),
                Developer = JsonRead.Str(root, 200, "developer", "developerName"),
                Subtitle = JsonRead.Str(root, 300, "subtitle"),
                Description = JsonRead.Str(root, 16_000, "description"),
                IconUrl = JsonRead.Url(root, "iconUrl", "iconURL"),
                Category = JsonRead.Str(root, 64, "category"),
                Modification = JsonRead.Str(root, 32, "modification", "modificationType") is { } m && !char.IsDigit(m[0]) && m[0] != '-' &&
                               Enum.TryParse<ModificationType>(m, ignoreCase: true, out var mt) && Enum.IsDefined(mt)
                    ? mt
                    : ModificationType.Unknown,
                IncludePrereleases = JsonRead.Bool(root, "includePrereleases") ?? true,
                AssetPattern = JsonRead.Str(root, 200, "assetPattern"),
            };
        }
        catch (JsonException)
        {
            return ctx;
        }
    }
}
