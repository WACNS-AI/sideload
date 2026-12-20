using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;

namespace IPAHub.UnitTests.PrivateFeedRoute;

/// <summary>The add-to-installer links of a private feed URL that is not https.</summary>
public sealed class PrivateFeedAddLinkTests
{
    private static readonly string Token = PrivateFeedToken.Generate().Token;

    [Theory]
    [InlineData("http://localhost:8080")]
    [InlineData("http://staging.hub.test")]
    [InlineData("HTTPS://hub.test")]
    public void Feather_and_KSign_get_no_add_link_for_a_url_that_does_not_start_with_https(string baseUrl)
    {
        // Feather and KSign drop anything after /source/ that does not start with the literal https://.
        foreach (var installer in new[] { InstallerKeys.Feather, InstallerKeys.KSign })
            Assert.Null(PrivateFeedRoutes.AddLink(installer, PrivateFeedRoutes.Url(baseUrl, Token, installer)));

        // The percent-encoded forms do not depend on the scheme.
        foreach (var installer in new[] { InstallerKeys.AltStore, InstallerKeys.SideStore, InstallerKeys.LiveContainer })
        {
            var url = PrivateFeedRoutes.Url(baseUrl, Token, installer);
            Assert.Equal($"{installer}://source?url={Uri.EscapeDataString(url)}", PrivateFeedRoutes.AddLink(installer, url));
        }

        Assert.Equal(3, PrivateFeedRoutes.Links(baseUrl, Token).Count(l => l.AddLink is not null));
    }

    [Fact]
    public void Feather_and_KSign_keep_the_raw_https_url()
    {
        foreach (var installer in new[] { InstallerKeys.Feather, InstallerKeys.KSign })
        {
            var url = PrivateFeedRoutes.Url("https://hub.test", Token, installer);
            Assert.Equal($"{installer}://source/{url}", PrivateFeedRoutes.AddLink(installer, url));
        }
    }
}
