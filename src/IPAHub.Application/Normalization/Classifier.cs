using IPAHub.Application.Sources;
using IPAHub.Domain;

namespace IPAHub.Application.Normalization;

/// <summary>
/// Maps upstream category text to <see cref="AppCategory"/> (spec §8). Only explicit category hints are used; names
/// and descriptions never decide the category. Anything unrecognised is Unknown, which is a valid category.
/// Admins can lock a category per application (Applications.CategoryLocked) to override this.
/// </summary>
public sealed class Classifier
{
    public const string RuleVersion = "category/1";

    private static readonly Dictionary<string, AppCategory> Map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["games"] = AppCategory.Games, ["game"] = AppCategory.Games, ["gaming"] = AppCategory.Games,
        ["emulator"] = AppCategory.Emulators, ["emulators"] = AppCategory.Emulators, ["emulation"] = AppCategory.Emulators,
        ["utilities"] = AppCategory.Utilities, ["utility"] = AppCategory.Utilities, ["tools"] = AppCategory.Utilities,
        ["tool"] = AppCategory.Utilities, ["productivity"] = AppCategory.Utilities,
        ["developer"] = AppCategory.DeveloperTools, ["developer-tools"] = AppCategory.DeveloperTools,
        ["developer tools"] = AppCategory.DeveloperTools, ["development"] = AppCategory.DeveloperTools,
        ["apps"] = AppCategory.Apps, ["app"] = AppCategory.Apps, ["entertainment"] = AppCategory.Apps,
        ["social"] = AppCategory.Apps, ["photo-video"] = AppCategory.Apps, ["photo & video"] = AppCategory.Apps,
        ["lifestyle"] = AppCategory.Apps, ["music"] = AppCategory.Apps, ["education"] = AppCategory.Apps,
        ["streaming"] = AppCategory.Apps, ["tweaked"] = AppCategory.Apps, ["tweaked apps"] = AppCategory.Apps,
        ["other"] = AppCategory.Unknown,
    };

    public AppCategory Classify(ParsedEntry e) => FromHint(e.CategoryHint);

    public static AppCategory FromHint(string? hint)
    {
        if (string.IsNullOrWhiteSpace(hint)) return AppCategory.Unknown;
        var h = hint.Trim();
        if (Map.TryGetValue(h, out var c)) return c;
        // Scarlet-style section names such as "Tweaked Apps" or "Games & Emulators": first recognised word wins.
        foreach (var word in h.Split([' ', '&', '/', ',', '-', '_'], StringSplitOptions.RemoveEmptyEntries))
            if (Map.TryGetValue(word, out var w) && w != AppCategory.Unknown) return w;
        return AppCategory.Unknown;
    }

    public static string Slug(AppCategory c) => c switch
    {
        AppCategory.DeveloperTools => "developer-tools",
        _ => c.ToString().ToLowerInvariant(),
    };

    public static bool TryParseSlug(string? slug, out AppCategory c)
    {
        c = AppCategory.Unknown;
        if (string.IsNullOrWhiteSpace(slug)) return false;
        foreach (var v in Enum.GetValues<AppCategory>())
            if (string.Equals(Slug(v), slug.Trim(), StringComparison.OrdinalIgnoreCase)) { c = v; return true; }
        return false;
    }
}
