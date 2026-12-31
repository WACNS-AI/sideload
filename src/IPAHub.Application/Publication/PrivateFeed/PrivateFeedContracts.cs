using System.Security.Cryptography;
using System.Text;
using IPAHub.Application.Ports;
using IPAHub.Contracts;

namespace IPAHub.Application.Publication.PrivateFeed;

/// <summary>
/// The secret of an unlisted source's private feed (spec §10). A token is <see cref="Marker"/> followed by 64 lower-case
/// hex characters (<see cref="RandomBytes"/> bytes from the system CSPRNG): URL-safe, and recognisable so that logs can be
/// scrubbed of it (<see cref="Redact"/>). Only its SHA-256 (<see cref="Hash"/>) and its first <see cref="PrefixLength"/>
/// characters are ever stored; the token itself is shown once, when it is created or rotated, and travels only in the path
/// of the feed URL (<see cref="PrivateFeedRoutes"/>). A presented token is looked up by its hash, never compared as text.
/// </summary>
public static class PrivateFeedToken
{
    public const string Marker = "ihf_";
    public const int RandomBytes = 32;
    /// <summary><see cref="Marker"/> + 64 lower-case hex characters.</summary>
    public const int Length = 68;
    /// <summary><see cref="Marker"/> + 8 hex characters, safe to show.</summary>
    public const int PrefixLength = 12;
    public const string Redacted = "ihf_[redacted]";

    /// <summary>Hex characters after the marker from which a run is treated as (part of) a token by <see cref="Redact"/>:
    /// one more than a display prefix carries, so a prefix is left alone.</summary>
    private const int RedactFromHexLength = PrefixLength - 4 + 1;

    /// <summary>A new token with what is stored of it. <see cref="Token"/> must never be logged or stored.</summary>
    public sealed record Generated(string Token, string Hash, string Prefix)
    {
        /// <summary>Never prints the token (records print every property by default).</summary>
        public override string ToString() => $"Generated {{ Token = <redacted>, Prefix = {Prefix} }}";
    }

    /// <summary>A new random token: <see cref="RandomBytes"/> bytes from <see cref="RandomNumberGenerator"/> as lower-case hex.</summary>
    public static Generated Generate()
    {
        var token = Marker + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(RandomBytes));
        return new Generated(token, Hash(token), PrefixOf(token));
    }

    /// <summary>The canonical (lower-case) form of a presented token. True only for <c>^ihf_[0-9a-f]{64}$</c> after
    /// lower-casing ASCII letters; nothing is trimmed and no other character is folded.</summary>
    public static bool TryNormalize(string? presented, out string token)
    {
        token = "";
        if (presented is null || presented.Length != Length) return false;
        Span<char> buffer = stackalloc char[Length];
        for (var i = 0; i < Length; i++)
        {
            var ch = presented[i];
            if (ch is >= 'A' and <= 'Z') ch = (char)(ch + ('a' - 'A'));
            var ok = i < Marker.Length ? ch == Marker[i] : ch is >= '0' and <= '9' or >= 'a' and <= 'f';
            if (!ok) return false;
            buffer[i] = ch;
        }

        token = new string(buffer);
        return true;
    }

    /// <summary>Lower-case hex SHA-256 of the UTF-8 token, 64 characters: the only form a token is stored and looked up in.</summary>
    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>The first <see cref="PrefixLength"/> characters: enough to tell tokens apart in the admin pages, useless as a secret.</summary>
    public static string PrefixOf(string token) => token.Length <= PrefixLength ? token : token[..PrefixLength];

    /// <summary>
    /// <paramref name="text"/> with every token, or longer part of one, replaced by <see cref="Redacted"/>: every run
    /// matching <c>ihf_[0-9A-Fa-f]{9,}</c> (the marker in any letter case, as <see cref="TryNormalize"/> accepts it). A
    /// display prefix (8 hex characters) is left alone. Null gives the empty string.
    /// </summary>
    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var at = text.IndexOf(Marker, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return text;

        StringBuilder? sb = null;
        var copied = 0;
        while (at >= 0)
        {
            var end = at + Marker.Length;
            while (end < text.Length && char.IsAsciiHexDigit(text[end])) end++;
            if (end - at - Marker.Length >= RedactFromHexLength)
            {
                sb ??= new StringBuilder(text.Length);
                sb.Append(text, copied, at - copied).Append(Redacted);
                copied = end;
            }

            at = end >= text.Length ? -1 : text.IndexOf(Marker, end, StringComparison.OrdinalIgnoreCase);
        }

        return sb is null ? text : sb.Append(text, copied, text.Length - copied).ToString();
    }
}

/// <summary>
/// The URLs of the private feed: <c>/private/{token}/{installer}.json</c>. The token is a path segment because installers
/// take a plain URL only (no headers, no credentials in the URL). Every path under <see cref="Prefix"/> is treated as
/// carrying a secret: logs record it through <see cref="RedactPath"/>.
/// </summary>
public static class PrivateFeedRoutes
{
    public const string Prefix = "/private";
    public const string RouteTemplate = "/private/{token}/{installer}.json";
    public const string RedactedSegment = "[redacted]";

    /// <summary><c>/private/{token}/{installer}.json</c>.</summary>
    public static string Path(string token, string installer) => $"{Prefix}/{token}/{installer}.json";

    /// <summary>The absolute feed URL under <paramref name="baseUrl"/> (the public base URL of the site).</summary>
    public static string Url(string baseUrl, string token, string installer) => baseUrl.TrimEnd('/') + Path(token, installer);

    /// <summary><c>/private</c> or <c>/private/...</c> (ordinal, ignoring case).</summary>
    public static bool IsPrivatePath(string? path) =>
        path is not null
        && path.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
        && (path.Length == Prefix.Length || path[Prefix.Length] == '/');

    /// <summary><c>/private/&lt;anything&gt;/rest</c> becomes <c>/private/[redacted]/rest</c> (also without a rest); other
    /// paths are returned unchanged; null gives the empty string.</summary>
    public static string RedactPath(string? path)
    {
        if (path is null) return "";
        if (!IsPrivatePath(path) || path.Length <= Prefix.Length + 1) return path;
        var rest = path.IndexOf('/', Prefix.Length + 1);
        return $"{Prefix}/{RedactedSegment}{(rest < 0 ? "" : path[rest..])}";
    }

    /// <summary>The add-to-installer link for a feed URL: <c>altstore://source?url=</c>, <c>sidestore://source?url=</c>,
    /// <c>livecontainer://source?url=</c> followed by <see cref="Uri.EscapeDataString(string)"/> of the URL;
    /// <c>feather://source/</c> and <c>ksign://source/</c> followed by the raw URL, only for an <c>https://</c> URL (Feather
    /// and KSign ignore anything after <c>/source/</c> that does not start with it, so the link would add nothing); null
    /// for Feather and KSign with any other URL, for esign and scarlet (copy only) and for an unknown installer.</summary>
    public static string? AddLink(string installer, string feedUrl) => installer switch
    {
        InstallerKeys.AltStore or InstallerKeys.SideStore or InstallerKeys.LiveContainer => $"{installer}://source?url={Uri.EscapeDataString(feedUrl)}",
        InstallerKeys.Feather or InstallerKeys.KSign when feedUrl.StartsWith("https://", StringComparison.Ordinal) => $"{installer}://source/{feedUrl}",
        _ => null,
    };

    /// <summary>One entry per <see cref="InstallerKeys.All"/>, in that order.</summary>
    public static IReadOnlyList<(string Installer, string Url, string? AddLink)> Links(string baseUrl, string token) =>
        InstallerKeys.All.Select(installer =>
        {
            var url = Url(baseUrl, token, installer);
            return (installer, url, AddLink(installer, url));
        }).ToList();
}

/// <summary>One unlisted source's own exportable listings, read from the live database.</summary>
public sealed record PrivateFeedCatalog(SourceRecord Source, CatalogSnapshot Snapshot);

/// <summary>Reads what an unlisted source's private feed exports: only that source's own listings, versions and links,
/// from the live database (never the published snapshot), under the rights rule a listed source is held to.</summary>
public interface IPrivateFeedReader
{
    /// <summary>Null when the source does not exist or <see cref="IPAHub.Domain.PublicationPolicy.SourceMayServePrivateFeed"/>
    /// is false at read time. <c>Snapshot.Apps</c>: this source's listings only (stated metadata preferred), most recently
    /// updated first, then ids (<see cref="ExportOrder.MostRecentFirst"/>); <c>Snapshot.Sources</c>: this source only.</summary>
    Task<PrivateFeedCatalog?> LoadAsync(long sourceId, DateTimeOffset now, CancellationToken ct);
}
