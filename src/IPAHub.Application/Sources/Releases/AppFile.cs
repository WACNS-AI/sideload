using System.Security.Cryptography;
using System.Text;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Releases;

/// <summary>One app file of a release list, before anything is known about its content.</summary>
/// <param name="Key">Identity of the file: a release can replace a file under the same address, size and digest tell.</param>
/// <param name="Release">Position of its release in the document; 0 is the newest.</param>
/// <param name="NameMatches">The source's settings would pick this file of its release by name.</param>
public sealed record AppFile(string Key, string Name, string Url, long? Size, string Tag, DateTimeOffset? PublishedAt, int Release, bool NameMatches)
{
    public static string KeyOf(string url, long? size, string? sha256) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{url}\n{size}\n{sha256}")));
}

/// <summary>What is known about a file.</summary>
/// <param name="Done">It was opened, or never can be: it is not opened again.</param>
/// <param name="BundleId">The app ID inside; null: not opened, or not a readable app file.</param>
/// <param name="Doubt">Why the file itself looks modified, copied or not for an iPhone; null: it does not.</param>
public sealed record AppFileFacts(bool Done, string? BundleId = null, string? AppName = null, string? Doubt = null)
{
    public static AppFileFacts Unknown { get; } = new(false);
}

/// <summary>What is known about an app of a project other than the source's own.</summary>
/// <param name="Verdict">Listed: nothing speaks against it. Waiting: not all checks could be made yet.</param>
/// <param name="Approved">An administrator approved it, so a doubt about one of its files does not count either.</param>
public sealed record AppVerdict(AppFileState Verdict, string? Reason = null, bool Approved = false);

/// <summary>The app a release file is listed under.</summary>
/// <param name="Own">The app the source's settings describe: they name it.</param>
/// <param name="EntryId">Tells the apps of one source apart.</param>
/// <param name="Successor">Not the source's own app by its ID, but its newest file has the name expected of that app: the
/// developer changed the app ID, so what the settings say about the app still fits.</param>
public sealed record ListedApp(string BundleId, string Name, bool Own, string EntryId, string? IconUrl = null, bool Successor = false);

/// <param name="AppKey">What a decision about the app in the file is kept under: its canonical ID, with the name for an edition
/// that shares the ID of the source's own app. Null for the own app and for an unknown one: nothing to decide.</param>
public sealed record SortedFile(AppFile File, AppFileState State, string? Reason, ListedApp? App, string? AppKey = null);
