using System.Text.RegularExpressions;

namespace IPAHub.Domain;

/// <summary>
/// CFBundleIdentifier validation. Apple allows A–Z, a–z, 0–9, hyphen and period. An underscore is accepted too: sideloaded apps
/// have it (Flutter projects by default), and signing gives them an ID of Apple's form. Bundle IDs are not proof of identity
/// (spec §7): two different apps or mods may share one.
/// </summary>
public static partial class BundleIdentifier
{
    public const int MaxLength = 255;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9_\-]*(\.[A-Za-z0-9_\-]+)+$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool IsValid(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= MaxLength && Pattern().IsMatch(value);

    /// <summary>Bundle IDs compare case-insensitively on iOS; canonical form is lower-case.</summary>
    public static string Canonical(string value) => value.Trim().ToLowerInvariant();
}
