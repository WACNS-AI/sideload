namespace IPAHub.Domain;

/// <summary>
/// GitHub's addresses for the picture of an account: <c>github.com/{owner}.png</c> and
/// <c>avatars.githubusercontent.com</c>. They show a person or an organization, not an app, so such an address is never
/// taken as an app's icon, whoever states it (ADR 0015).
/// </summary>
public static class AccountPicture
{
    public static bool Is(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Host.StartsWith("avatars", StringComparison.OrdinalIgnoreCase)
            && uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase)) return true;
        // One path segment: an image inside a repository has more.
        return uri.Host is "github.com" or "www.github.com" && uri.Segments.Length == 2
            && uri.AbsolutePath.EndsWith(".png", StringComparison.OrdinalIgnoreCase);
    }
}
