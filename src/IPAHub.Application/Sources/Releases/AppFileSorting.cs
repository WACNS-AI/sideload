using System.Text.RegularExpressions;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Releases;

/// <summary>
/// Decides which app each file of a release list belongs to and whether it is listed (ADR 0017). The app ID inside the file
/// decides; the name only chooses between files of the same app and stands in for files that were not opened. Pure.
/// </summary>
public static partial class AppFileSorting
{
    public const string ByName = "Recognised by its name; the file was not opened.";

    /// <summary>The files to open, most useful first: those of the newest release with app files, then those whose name
    /// is not the expected one. An older file with the expected name is taken for the source's own app, unless an opened
    /// one with such a name turned out to be another app.</summary>
    public static IReadOnlyList<AppFile> ToOpen(IReadOnlyList<AppFile> files, Func<AppFile, AppFileFacts> facts, string ownBundleId)
    {
        if (files.Count == 0) return [];
        var newest = files.Min(f => f.Release);
        var trusted = NamesAreTrusted(files, facts, ownBundleId);
        return files.Where(f => !facts(f).Done && (f.Release == newest || !f.NameMatches || !trusted))
            .OrderBy(f => f.Release != newest).ThenBy(f => f.NameMatches).ThenBy(f => f.Release).ToList();
    }

    private static bool NamesAreTrusted(IReadOnlyList<AppFile> files, Func<AppFile, AppFileFacts> facts, string ownBundleId) =>
        !files.Any(f => f.NameMatches && facts(f).BundleId is { } id && !Same(id, ownBundleId));

    /// <param name="own">The source's own app, as its settings describe it.</param>
    /// <param name="pattern">The file name the settings expect.</param>
    /// <param name="verdict">What is known about another app, by its <see cref="SortedFile.AppKey"/>.</param>
    public static IReadOnlyList<SortedFile> Sort(IReadOnlyList<AppFile> files, Func<AppFile, AppFileFacts> facts, (string BundleId, string Name) own,
        string? pattern, Func<string, AppVerdict> verdict)
    {
        var result = new Dictionary<string, SortedFile>(StringComparer.Ordinal);
        void Put(AppFile f, AppFileState state, string? reason = null, ListedApp? app = null) => result[f.Key] = new SortedFile(f, state, reason, app);

        // First what each file is on its own.
        var ownId = BundleIdentifier.Canonical(own.BundleId);
        var trusted = NamesAreTrusted(files, facts, own.BundleId);
        var usable = new List<(AppFile File, string Id, string? Name)>();
        foreach (var release in files.GroupBy(f => f.Release))
        {
            // A build for another device says nothing about the unopened iPhone build beside it.
            var ownOpened = release.Any(f => facts(f).BundleId is { } id && Same(id, own.BundleId) && !AppDoubts.IsOtherDevice(facts(f).Doubt));
            foreach (var f in release)
            {
                var known = facts(f);
                if (known.BundleId is null)
                {
                    // Not opened: its name stands in, as long as names have not proven wrong and no opened file is the app.
                    if (f.NameMatches && trusted && !ownOpened) usable.Add((f, ownId, null));
                    else if (known.Done) Put(f, AppFileState.Unreadable, known.Doubt ?? "Not a readable app file.");
                    else Put(f, AppFileState.Waiting, "Not opened yet.");
                    continue;
                }

                var id = BundleIdentifier.Canonical(known.BundleId);
                if (id == ownId)
                {
                    usable.Add((f, id, known.AppName));
                    continue;
                }

                var app = verdict(id);
                if (app.Verdict != AppFileState.Listed) Put(f, app.Verdict, app.Reason);
                else if (known.Doubt is not null && !app.Approved) Put(f, AppFileState.Quarantined, known.Doubt);
                else usable.Add((f, id, known.AppName));
            }
        }

        // Then which of the files with the same app ID in one release gives the app its download. Editions that share an ID
        // but not a name are apps of their own.
        var editions = new HashSet<(string Id, string NameKey)>();
        var picks = new List<(AppFile File, string Id, string? Name)>();
        foreach (var group in usable.GroupBy(u => (u.File.Release, u.Id)))
        {
            // A build for another device gives way to any that runs on an iPhone or iPad, whatever the names say.
            var iphone = group.Where(u => !AppDoubts.IsOtherDevice(facts(u.File).Doubt)).ToList();
            var builds = iphone.Count > 0 ? iphone : group.ToList();
            var ranked = builds.OrderByDescending(u => u.File.NameMatches)
                .ThenByDescending(u => facts(u.File).Doubt is null)
                .ThenByDescending(u => u.Id == ownId && Key(u.Name) == Key(own.Name))
                .ThenByDescending(u => u.Id == ownId ? Closeness(u.File.Name, pattern) : 0).ToList();
            foreach (var other in group.Except(builds)) Put(other.File, AppFileState.SameApp, $"A build for another device of the app in {ranked[0].File.Name}.");
            foreach (var edition in ranked.GroupBy(u => Key(u.Name)))
            {
                picks.Add(edition.First());
                foreach (var other in edition.Skip(1))
                    Put(other.File, AppFileState.SameApp, $"Another build of the app in {edition.First().File.Name}.");
                if (edition.Key != Key(ranked[0].Name)) editions.Add((group.Key.Id, edition.Key));
            }
        }

        foreach (var (file, id, name) in picks)
        {
            var isEdition = name is not null && editions.Contains((id, Key(name)));
            if (id == ownId && !isEdition)
            {
                Put(file, AppFileState.Listed, name is null ? ByName : null, new ListedApp(own.BundleId, own.Name, true, own.BundleId));
                continue;
            }

            // Other apps were judged above; an edition under the own app's ID only turns out to be one here.
            if (id == ownId && verdict($"{id}/{Key(name)}") is var edition)
            {
                if (edition.Verdict != AppFileState.Listed)
                {
                    Put(file, edition.Verdict, edition.Reason);
                    continue;
                }

                if (facts(file).Doubt is { } doubt && !edition.Approved)
                {
                    Put(file, AppFileState.Quarantined, doubt);
                    continue;
                }
            }

            Put(file, AppFileState.Listed, null, new ListedApp(facts(file).BundleId!, name ?? facts(file).BundleId!, false, isEdition ? $"{id}/{Key(name)}" : id));
        }

        // One name per app: the newest file's. A name that changes from release to release would make each a listing of its own.
        var ownReleases = picks.Where(p => p.Id == ownId).Select(p => p.File.Release).ToHashSet();
        var newest = picks.Where(p => result[p.File.Key].App is { Own: false }).GroupBy(p => result[p.File.Key].App!.EntryId)
            .ToDictionary(g => g.Key, g => g.MinBy(p => p.File.Release), StringComparer.Ordinal);
        return files.Select(f => result[f.Key] with { AppKey = AppKey(f) }).Select(s => s.App is { Own: false } a && newest[a.EntryId] is var n
            ? s with { App = a with { Name = n.Name ?? a.Name, Successor = n.File.NameMatches && !ownReleases.Contains(n.File.Release) } } : s).ToList();

        string? AppKey(AppFile f)
        {
            if (facts(f).BundleId is not { } bundle) return null;
            var id = BundleIdentifier.Canonical(bundle);
            if (id != ownId) return id;
            return facts(f).AppName is { } name && editions.Contains((id, Key(name))) ? $"{id}/{Key(name)}" : null;
        }
    }

    private static bool Same(string a, string b) => BundleIdentifier.Canonical(a) == BundleIdentifier.Canonical(b);

    private static string Key(string? name) => TextNormalizer.NameKey(name);

    [GeneratedRegex(@"[\p{L}]+")]
    private static partial Regex Words();

    /// <summary>How alike two file names are, by the words in them (0 to 1): a renamed file usually keeps some.</summary>
    internal static double Closeness(string name, string? pattern)
    {
        if (pattern is null) return 0;
        var a = Words().Matches(name.ToLowerInvariant()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        var b = Words().Matches(pattern.ToLowerInvariant()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
        var union = a.Union(b).Count();
        return union == 0 ? 0 : (double)a.Intersect(b).Count() / union;
    }
}
