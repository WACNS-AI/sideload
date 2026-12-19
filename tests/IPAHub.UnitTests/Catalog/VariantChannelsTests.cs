using IPAHub.Application.Normalization;
using IPAHub.Application.Sources;
using IPAHub.Domain;

namespace IPAHub.UnitTests.Catalog;

/// <summary>The release channel a variant key states (<see cref="VariantChannels"/>): only the explicit upstream hint
/// counts; a name, a version or a truncated key never does.</summary>
public sealed class VariantChannelsTests
{
    [Theory]
    [InlineData("delta:beta")]
    [InlineData("modified:youtube:beta")]
    [InlineData("opensource:delta:beta")]
    [InlineData("beta:beta")] // an application called Beta with the beta hint
    public void A_key_that_ends_in_the_beta_hint_is_beta(string key) => Assert.Equal("Beta", VariantChannels.FromKey(key));

    [Theory]
    [InlineData("")]
    [InlineData("default")]
    [InlineData("delta")]
    [InlineData("beta")] // one segment: a name key, not a hint
    [InlineData("modified:beta")] // modification hint + an application called Beta
    [InlineData("opensource:beta")]
    [InlineData("delta:nightly")]
    [InlineData("delta:Beta")] // hints are stored lower-case; anything else was not written by the normalizer
    [InlineData("delta:beta2")]
    [InlineData("delta:betatesters")]
    [InlineData("deltabeta")]
    [InlineData("beta:delta")]
    [InlineData("delta:beta:")]
    [InlineData("modified:delta:beta:0123456789abcdef")] // cut to the length limit: ends in a hash
    public void Everything_else_is_not_stated(string key) => Assert.Null(VariantChannels.FromKey(key));

    [Fact]
    public void A_null_key_is_not_stated() => Assert.Null(VariantChannels.FromKey(null!));

    [Fact]
    public void A_channel_is_never_inferred_from_a_name_or_version()
    {
        var normalizer = new ListingNormalizer(new Classifier());
        NormalizedListing Normalize(string name, string version, string? hint, ModificationType modification = ModificationType.Unknown) =>
            normalizer.Normalize(new ParsedEntry
            {
                Name = name,
                BundleId = "com.example.app",
                VariantHint = hint,
                ModificationHint = modification,
                Versions = [new ParsedVersion(version, null, null, "https://dl.example.com/app.ipa", null, null, null, null)],
            })!;

        // The keys the normalizer really writes: only the upstream hint makes a build a beta.
        Assert.Equal("Beta", VariantChannels.FromKey(Normalize("Delta", "1.0", "beta").VariantKey));
        Assert.Equal("Beta", VariantChannels.FromKey(Normalize("Delta", "1.0", "beta", ModificationType.Modified).VariantKey));
        Assert.Null(VariantChannels.FromKey(Normalize("Delta Beta", "1.0", null).VariantKey));
        Assert.Null(VariantChannels.FromKey(Normalize("Delta", "2.0-beta.3", null).VariantKey));
        Assert.Null(VariantChannels.FromKey(Normalize("Beta", "1.0", null, ModificationType.Modified).VariantKey));
        Assert.Null(VariantChannels.FromKey(Normalize("Beta", "1.0", null, ModificationType.OpenSource).VariantKey));

        // A key over the length limit is cut and ends in a hash: the hint is gone, so nothing is stated.
        var longKey = Normalize(new string('x', 190), "1.0", "beta").VariantKey;
        Assert.DoesNotContain(":beta", longKey, StringComparison.Ordinal);
        Assert.Null(VariantChannels.FromKey(longKey));
    }
}
