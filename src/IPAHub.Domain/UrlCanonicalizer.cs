using System.Security.Cryptography;
using System.Text;

namespace IPAHub.Domain;

/// <summary>
/// Canonical form of source and download URLs, for de-duplicating aliases (spec §5). Lower-cases scheme and host,
/// drops a default port, the fragment and an empty path. The query string is kept byte-for-byte: signed URLs depend on
/// it and parameter order may matter. An IPv6 literal host keeps its brackets and is written in its compressed
/// lower-case form (<c>https://[2606:4700::1]/x</c>); a zone/scope id (<c>%eth0</c>) is rejected, it only has meaning
/// on one machine.
/// </summary>
public static class UrlCanonicalizer
{
    public const int MaxUrlLength = 2048;

    public static bool TryCanonicalize(string? raw, out string canonical, bool allowHttp = false)
    {
        canonical = string.Empty;
        if (string.IsNullOrWhiteSpace(raw)) return false;
        raw = raw.Trim();
        if (raw.Length > MaxUrlLength) return false;
        if (!Uri.TryCreate(raw, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps && !(allowHttp && uri.Scheme == Uri.UriSchemeHttp)) return false;
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false; // spec §14: reject userinfo
        if (string.IsNullOrEmpty(uri.Host)) return false;

        string host;
        if (uri.HostNameType == UriHostNameType.IPv6)
        {
            // IdnHost drops the brackets (and keeps a zone id); Host is the bracketed, normalized literal.
            if (uri.IdnHost.Contains('%')) return false;
            host = uri.Host.ToLowerInvariant();
        }
        else
        {
            host = uri.IdnHost.ToLowerInvariant().TrimEnd('.');
        }

        var sb = new StringBuilder(raw.Length);
        sb.Append(uri.Scheme.ToLowerInvariant()).Append("://").Append(host);
        if (!uri.IsDefaultPort) sb.Append(':').Append(uri.Port);
        var path = uri.AbsolutePath;
        sb.Append(string.IsNullOrEmpty(path) ? "/" : path);
        sb.Append(uri.Query);
        canonical = sb.ToString();
        return true;
    }

    public static string Canonicalize(string raw, bool allowHttp = false) =>
        TryCanonicalize(raw, out var c, allowHttp) ? c : throw new FormatException("Not an acceptable URL.");

    /// <summary>SHA-256 of the canonical URL, hex lower-case (64 chars). Used for unique indexes on long URLs.</summary>
    public static string Hash(string canonicalUrl) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalUrl)));

    /// <summary>The URL with its query string removed, for logs (spec §14: never log signed query credentials).</summary>
    public static string Redact(string? url)
    {
        if (string.IsNullOrEmpty(url)) return string.Empty;
        var q = url.IndexOfAny(['?', '#']);
        return q < 0 ? url : url[..q] + (url[q] == '?' ? "?…" : string.Empty);
    }
}
