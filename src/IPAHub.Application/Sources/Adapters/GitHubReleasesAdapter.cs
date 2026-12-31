using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// The JSON array returned by <c>GET https://api.github.com/repos/{owner}/{repo}/releases</c> (or the single object of
/// <c>/releases/latest</c> / <c>/releases/tags/{tag}</c>). Each non-draft release with an <c>.ipa</c> asset is one version:
/// <c>tag_name</c> → version, <c>published_at</c> → date, asset <c>browser_download_url</c>/<c>size</c>/<c>digest</c>,
/// <c>body</c> → changelog. Prereleases form a separate "beta" variant. The release JSON has no bundle ID or app name,
/// so they come from the source's settings (<see cref="AdapterContext"/>); without a bundle ID the parse fails.
/// It has no icon either: without one in the settings the icon stays unknown here, and ingestion reads it from the app file
/// (<see cref="Ports.IAppIconReader"/>). The repository owner's picture is not the app's icon and is never used as one.
/// Field mapping and research notes: docs/formats/source-formats.md.
/// </summary>
public sealed class GitHubReleasesAdapter : ReleaseListAdapter
{
    public override SourceFormat Format => SourceFormat.GitHubReleases;
    public override string Version => "github-releases/6";

    protected override string Service => "GitHub";
    protected override string Kind => "github-releases";
    protected override string UnpublishedName => "draft";
    protected override string[] DateNames => ["published_at", "created_at"];
    protected override string ChangelogName => "body";

    protected override bool IsRelease(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object &&
        JsonRead.Prop(e, "tag_name") is { ValueKind: JsonValueKind.String } &&
        JsonRead.Prop(e, "assets") is { ValueKind: JsonValueKind.Array };

    protected override bool IsUnpublished(JsonElement release) => JsonRead.Bool(release, "draft") == true;
    protected override bool IsPrerelease(JsonElement release) => JsonRead.Bool(release, "prerelease") == true;
    protected override string? RawFields(JsonElement release) => JsonRead.Subset(release, ["html_url"]);

    protected override IEnumerable<ReleaseFile> Files(JsonElement release, AdapterContext context, bool all)
    {
        foreach (var a in JsonRead.Array(release, "assets").Take(500))
        {
            if (a.ValueKind != JsonValueKind.Object) continue;
            var name = JsonRead.Str(a, 300, "name");
            if (!IsIpa(name)) continue;
            if (JsonRead.Str(a, 32, "state") is { } state && !string.Equals(state, "uploaded", StringComparison.OrdinalIgnoreCase)) continue;
            if (JsonRead.Url(a, "browser_download_url") is not { } url) continue;
            yield return new ReleaseFile(name!, url, JsonRead.Size(a, "size"), JsonRead.Sha256(a, "digest"));
        }
    }
}
