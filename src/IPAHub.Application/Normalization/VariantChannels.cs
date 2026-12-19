namespace IPAHub.Application.Normalization;

/// <summary>
/// The release channel a variant key states (spec §8: unknown is valid, nothing is inferred). A variant key is built by
/// <see cref="ListingNormalizer"/> from up to three parts joined with ':': the modification hint ("modified" or
/// "opensource"), the name key, and the explicit upstream variant hint. Only that last part can state a channel, and the
/// only channel an upstream states today is "beta" (the AltStore and ESign <c>beta</c> flag, a GitHub pre-release).
/// A channel is never guessed from a display name or a version string.
/// </summary>
public static class VariantChannels
{
    public const string Beta = "Beta";

    private const string BetaHint = "beta";

    /// <summary>
    /// "Beta" when <paramref name="variantKey"/> ends in the upstream hint "beta"; otherwise null (not stated).
    /// <para>The key must have at least two ':' segments with the last exactly "beta". The two-segment form whose first
    /// segment is "modified" or "opensource" is a modification hint followed by a name key, so there "beta" is an
    /// application that is merely called Beta, not a channel. A key cut to its length limit ends in a hash, never in the
    /// hint, and states nothing.</para>
    /// </summary>
    public static string? FromKey(string variantKey)
    {
        if (string.IsNullOrEmpty(variantKey)) return null;
        var parts = variantKey.Split(':');
        if (parts.Length < 2 || !string.Equals(parts[^1], BetaHint, StringComparison.Ordinal)) return null;
        if (parts.Length == 2 && parts[0] is "modified" or "opensource") return null; // modification hint + name key
        return Beta;
    }
}
