using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources.Adapters;

/// <summary>
/// The JSON array returned by <c>GET https://{gitlab host}/api/v4/projects/{id}/releases</c> (or the single object of
/// <c>/releases/{tag}</c>). Each release with an <c>.ipa</c> link is one version: <c>tag_name</c> → version,
/// <c>released_at</c> → date, <c>description</c> → changelog. GitLab states no size, checksum or prerelease flag.
/// Files dropped into the release notes instead of being added as a release link are read from the notes, but only when
/// they are uploads of the same project. Field mapping: docs/formats/source-formats.md.
/// </summary>
public sealed class GitLabReleasesAdapter : ReleaseListAdapter
{
    public override SourceFormat Format => SourceFormat.GitLabReleases;
    public override string Version => "gitlab-releases/3";

    protected override string Service => "GitLab";
    protected override string Kind => "gitlab-releases";
    protected override string UnpublishedName => "upcoming";
    protected override string[] DateNames => ["released_at", "created_at"];
    protected override string ChangelogName => "description";

    protected override bool IsRelease(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object &&
        JsonRead.Prop(e, "tag_name") is { ValueKind: JsonValueKind.String } &&
        JsonRead.Prop(e, "assets") is { ValueKind: JsonValueKind.Object } assets &&
        JsonRead.Prop(assets, "links") is { ValueKind: JsonValueKind.Array };

    protected override bool IsUnpublished(JsonElement release) => JsonRead.Bool(release, "upcoming_release") == true;

    protected override string? RawFields(JsonElement release) =>
        JsonRead.Prop(release, "_links") is { ValueKind: JsonValueKind.Object } links ? JsonRead.Subset(links, ["self"]) : null;

    protected override IEnumerable<ReleaseFile> Files(JsonElement release, AdapterContext context, bool all)
    {
        var found = false;
        if (JsonRead.Prop(release, "assets") is { ValueKind: JsonValueKind.Object } assets)
        {
            foreach (var link in JsonRead.Array(assets, "links").Take(500))
            {
                if (link.ValueKind != JsonValueKind.Object) continue;
                // A link's name is free text ("iOS build"), so the address decides; the name counts only when it says .ipa.
                var url = JsonRead.Url(link, "url");
                var direct = JsonRead.Url(link, "direct_asset_url");
                var name = JsonRead.Str(link, 300, "name");
                var file = FileName(url) is { } u && IsIpa(u) ? (u, url) : FileName(direct) is { } d && IsIpa(d) ? (d, direct) : (name, url ?? direct);
                if (!IsIpa(file.Item1) || file.Item2 is null) continue;
                var linked = new ReleaseFile(file.Item1!, file.Item2);
                found |= Matches(linked, context);
                yield return linked;
            }
        }

        if (found && !all) yield break;
        foreach (var upload in Uploads(release, context.SourceUrl)) yield return upload;
    }

    /// <summary>Markdown links to .ipa uploads in the notes: <c>[App.ipa](/uploads/{hash}/App.ipa)</c>, or the same as a
    /// full address of the same project. GitLab also writes that address with the project's number, which the release does
    /// not state, so it must equal the number in the source's own address. Links to anything else are not files of this
    /// release.</summary>
    private static IEnumerable<ReleaseFile> Uploads(JsonElement release, string? sourceUrl)
    {
        if (JsonRead.Prop(release, "_links") is not { ValueKind: JsonValueKind.Object } links ||
            JsonRead.Url(links, "self") is not { } self ||
            self.IndexOf("/-/", StringComparison.Ordinal) is not (> 0 and var end) ||
            JsonRead.Prop(release, "description") is not { ValueKind: JsonValueKind.String } prop ||
            prop.GetString() is not { } notes) yield break;

        var project = self[..end];
        var numbered = ProjectId(sourceUrl) is { } id ? $"{new Uri(self).GetLeftPart(UriPartial.Authority)}/-/project/{id}/uploads/" : null;
        var at = 0;
        for (var scanned = 0; scanned < 500 && (at = notes.IndexOf("](", at, StringComparison.Ordinal)) >= 0; scanned++)
        {
            at += 2;
            var close = notes.IndexOf(')', at);
            if (close < 0) yield break;
            var target = notes[at..close];
            var url = target.StartsWith("/uploads/", StringComparison.Ordinal) ? project + target
                : target.StartsWith(project + "/uploads/", StringComparison.Ordinal) ||
                  (numbered is not null && target.StartsWith(numbered, StringComparison.Ordinal)) ? target
                : null;
            if (JsonRead.UrlValue(url) is { } ok && FileName(ok) is { } name && IsIpa(name)) yield return new ReleaseFile(name, ok);
        }
    }

    /// <summary>The number in <c>.../projects/{number}/releases</c>, or null when the address names the project another way.</summary>
    private static string? ProjectId(string? sourceUrl)
    {
        if (sourceUrl is null || !Uri.TryCreate(sourceUrl, UriKind.Absolute, out var uri)) return null;
        var at = Array.IndexOf(uri.Segments, "projects/");
        if (at < 0 || at + 1 >= uri.Segments.Length) return null;
        var id = uri.Segments[at + 1].TrimEnd('/');
        return id.Length > 0 && id.All(char.IsAsciiDigit) ? id : null;
    }

    private static string? FileName(string? url) =>
        url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri) ? Uri.UnescapeDataString(uri.Segments[^1]) : null;
}
