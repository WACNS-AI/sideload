namespace IPAHub.Domain;

/// <summary>
/// Which source addresses name the same document. <see cref="Key"/> is only ever compared, never fetched or stored: the
/// source keeps the address it was added with. Only equivalences that hold by construction are folded:
/// <list type="bullet">
/// <item>GitHub's ways to read one file of one branch or tag: <c>raw.githubusercontent.com/o/r/main/f</c>, the same with
/// <c>refs/heads/</c>, <c>github.com/o/r/raw/main/f</c>, <c>github.com/o/r/blob/main/f?raw=true</c> and
/// <c>cdn.jsdelivr.net/gh/o/r@main/f</c>.</item>
/// <item>The releases of one GitHub repository: <c>api.github.com/repos/o/r/releases</c> and <c>/releases/latest</c>.</item>
/// <item>Upper and lower case in a GitHub owner or repository name, and a trailing slash.</item>
/// </list>
/// The case of a file path or branch is kept, <c>HEAD</c> is not resolved to a branch, and any other query string is part
/// of the identity. Addresses that differ in other ways but serve one document are caught by its content hash instead.
/// </summary>
public static class SourceUrlIdentity
{
    /// <summary>The identity of an address already in the form of <see cref="UrlCanonicalizer"/>.</summary>
    public static string Key(string canonicalUrl)
    {
        if (!Uri.TryCreate(canonicalUrl, UriKind.Absolute, out var uri)) return canonicalUrl;
        var s = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var rawBlob = uri.Query.Equals("?raw=true", StringComparison.OrdinalIgnoreCase) || uri.Query.Equals("?raw=1", StringComparison.Ordinal);
        if (uri.IsDefaultPort && (uri.Query.Length == 0 || rawBlob))
        {
            switch (uri.Host.ToLowerInvariant())
            {
                case "raw.githubusercontent.com" when uri.Query.Length == 0 && s.Length >= 4:
                    return File(s[0], s[1], s[2..]);
                case "github.com" when s.Length >= 5 && (s[2] == "raw" || s[2] == "blob" && rawBlob):
                    return File(s[0], s[1], s[3..]);
                case "github.com" when uri.Query.Length == 0 && s.Length >= 2:
                    return $"https://github.com/{Repo(s[0], s[1])}/{string.Join('/', s[2..])}";
                case "cdn.jsdelivr.net" when uri.Query.Length == 0 && s.Length >= 4 && s[0] == "gh" && s[2].IndexOf('@') is var at and > 0 && at < s[2].Length - 1:
                    return File(s[1], s[2][..at], [s[2][(at + 1)..], .. s[3..]]);
                case "api.github.com" when uri.Query.Length == 0 && s.Length >= 4 && s[0] == "repos":
                    var rest = s.Length == 5 && s[3] == "releases" && s[4] == "latest" ? s[3..4] : s[3..];
                    return $"https://api.github.com/repos/{Repo(s[1], s[2])}/{string.Join('/', rest)}";
            }
        }

        return uri.Query.Length == 0 ? canonicalUrl.TrimEnd('/') : canonicalUrl;
    }

    /// <summary>True when both addresses name the same document.</summary>
    public static bool Same(string canonicalA, string canonicalB) => string.Equals(Key(canonicalA), Key(canonicalB), StringComparison.Ordinal);

    private static string File(string owner, string repo, string[] refAndPath)
    {
        if (refAndPath.Length > 3 && refAndPath[0] == "refs" && refAndPath[1] == "heads") refAndPath = refAndPath[2..];
        return $"github-file:{Repo(owner, repo)}/{string.Join('/', refAndPath.Select(Uri.UnescapeDataString))}";
    }

    private static string Repo(string owner, string repo) => $"{owner}/{repo}".ToLowerInvariant();
}
