using IPAHub.Domain;

namespace IPAHub.Application.Publication;

/// <summary>
/// The static files of every publication (spec §11). repo.json is the AltStore-format default because it is read by
/// the most installers. Category editions use the AltStore format too. Every file declares its own identifier
/// (repo.json the repository's, the others with their name appended, e.g. com.wacns.sideload.games) and its own URL as
/// <c>sourceURL</c> (see <see cref="EditionDefinition"/>), so installers can hold several editions side by side and
/// refresh each from its own file. Compatibility with each installer is untested until the real-device matrix in
/// docs/compatibility.md is filled in.
/// </summary>
public sealed class DefaultEditionCatalog : IEditionCatalog
{
    public const int LiteLimit = 1000;
    public const int MiniLimit = 250;
    public const int RecentDays = 14;

    private static ExportFilter All(string key) => new() { Key = key };

    private static ExportFilter Cat(string key, params AppCategory[] cats) => new() { Key = key, Categories = cats.ToHashSet() };

    private static ExportFilter Mod(string key, params ModificationType[] mods) => new() { Key = key, Modifications = mods.ToHashSet() };

    public IReadOnlyList<EditionDefinition> Editions { get; } =
    [
        new("repo.json", "altstore", All("all")),
        new("repo.full.json", "altstore-full", All("all")),
        new("repo.lite.json", "altstore", new ExportFilter { Key = "lite", Limit = LiteLimit, MaxVersionsPerApp = 3 }),
        new("repo.mini.json", "altstore", new ExportFilter { Key = "mini", Limit = MiniLimit, MaxVersionsPerApp = 1 }),

        new("repo.altstore.json", "altstore", All("all")),
        new("repo.sidestore.json", "sidestore", All("all")),
        new("repo.livecontainer.json", "livecontainer", All("all")),
        new("repo.feather.json", "feather", All("all")),
        new("repo.esign.json", "esign", All("all")),
        new("repo.ksign.json", "ksign", All("all")),
        new("repo.scarlet.json", "scarlet", All("all")),

        new("repo.games.json", "altstore", Cat("games", AppCategory.Games)),
        new("repo.apps.json", "altstore", Cat("apps", AppCategory.Apps)),
        new("repo.emulators.json", "altstore", Cat("emulators", AppCategory.Emulators)),
        new("repo.utilities.json", "altstore", Cat("utilities", AppCategory.Utilities, AppCategory.DeveloperTools)),
        new("repo.tweaked.json", "altstore", Mod("tweaked", ModificationType.Modified)),
        new("repo.opensource.json", "altstore", Mod("opensource", ModificationType.OpenSource)),
        new("repo.original.json", "altstore", Mod("original", ModificationType.Original)),
        new("repo.recent.json", "altstore", new ExportFilter { Key = "recent", UpdatedWithinDays = RecentDays }),
        new("repo.verified.json", "altstore", new ExportFilter { Key = "verified", VerifiedOnly = true }),
    ];
}
