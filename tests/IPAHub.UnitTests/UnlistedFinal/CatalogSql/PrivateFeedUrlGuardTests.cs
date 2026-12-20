using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.UnlistedFinal.CatalogSql;

/// <summary>
/// A private feed URL (<c>/private/&lt;token&gt;/&lt;installer&gt;.json</c>) is never accepted where a URL can become a candidate or a
/// source: the token would be stored in clear, and an approved candidate would publish the unlisted source's apps.
/// </summary>
public sealed class PrivateFeedUrlGuardTests
{
    private static string Token() => PrivateFeedToken.Generate().Token;

    public static TheoryData<string> FeedUrls()
    {
        var token = Token();
        return new TheoryData<string>
        {
            PrivateFeedRoutes.Url("https://hub.test", token, "altstore"),
            PrivateFeedRoutes.Url("https://hub.test/", token, "sidestore"),
            // Another host name of the site, a mirror, or a redirecting link: the shape is enough.
            $"https://mirror.example.org/private/{token}/feather.json",
            $"https://short.example.org/go?to=https%3A%2F%2Fhub.test%2Fprivate%2F{token}%2Fesign.json",
            // Letter case and percent-encoding the route still accepts.
            $"https://hub.test/PRIVATE/{token.ToUpperInvariant()}/scarlet.json",
            $"https://hub.test/private/ihf%5F{token[4..]}/ksign.json",
            $"https://hub.test/private/ihf_%61{token[5..]}/livecontainer.json",
        };
    }

    [Theory]
    [MemberData(nameof(FeedUrls))]
    public void A_feed_url_is_recognised(string url) => Assert.True(PrivateFeedUrlGuard.CarriesFeedToken(url));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://repo.example.com/apps.json")]
    [InlineData("https://repo.example.com/private/apps.json")]
    // A display prefix (8 hex characters) is not a token.
    [InlineData("https://repo.example.com/ihf_1a2b3c4d/apps.json")]
    [InlineData("https://repo.example.com/%zz/apps.json")]
    public void An_ordinary_url_is_not(string? url) => Assert.False(PrivateFeedUrlGuard.CarriesFeedToken(url));

    [Theory]
    [MemberData(nameof(FeedUrls))]
    public void A_public_submission_of_a_feed_url_is_refused(string url)
    {
        var e = Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new SubmitSourceRequest(url, null, null, true)));
        Assert.Equal("url", e.Parameter);
        // The answer never echoes the token.
        Assert.DoesNotContain("ihf_", e.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void An_ordinary_submission_is_still_accepted() =>
        Assert.Equal("https://repo.example.com/apps.json",
            PublicSubmissions.Validate(new SubmitSourceRequest("https://repo.example.com/apps.json", null, null, true)).CanonicalUrl);
}
