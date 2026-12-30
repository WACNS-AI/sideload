using IPAHub.Application.Normalization;
using IPAHub.Application.Sources;

namespace IPAHub.UnitTests.Icons;

public class AccountPictureTests
{
    [Theory]
    [InlineData("https://github.com/libretro.png", false)]
    [InlineData("https://github.com/DevZer0D4Y.png?size=512", false)]
    [InlineData("https://avatars.githubusercontent.com/u/4704228?v=4", false)]
    [InlineData("https://avatars1.githubusercontent.com/u/1", false)]
    [InlineData("https://github.com/owner/app/raw/main/icon.png", true)]
    [InlineData("https://raw.githubusercontent.com/owner/app/main/avatar.png", true)]
    [InlineData("https://example.org/owner.png", true)]
    [InlineData("https://sideload.wacns.com/icons/a.png", true)]
    public void An_account_picture_is_not_taken_as_an_icon(string url, bool kept)
    {
        var listing = Assert.Single(new ListingNormalizer(new Classifier()).Normalize(
        [
            new ParsedEntry
            {
                Name = "App", BundleId = "org.example.app", IconUrl = url,
                Versions = [new ParsedVersion("1.0", null, null, "https://example.org/a.ipa", null, null, null, null)],
            },
        ]));
        Assert.Equal(kept ? url : null, listing.IconUrl);
    }
}
