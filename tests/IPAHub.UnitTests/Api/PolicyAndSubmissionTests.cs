using System.Net;
using IPAHub.Contracts;
using IPAHub.Domain;
using IPAHub.Infrastructure.ReadModels;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Api;

public class PublishedFilterTests
{
    [Fact]
    public void Source_lists_agree_with_publication_policy_for_every_combination()
    {
        foreach (var status in Enum.GetValues<SourceStatus>())
        foreach (var trust in Enum.GetValues<TrustState>())
        foreach (var rights in Enum.GetValues<RightsState>())
        foreach (var visibility in Enum.GetValues<SourceVisibility>())
        {
            var inSql = PublishedFilter.SourceStatuses.Contains(status) && PublishedFilter.SourceTrusts.Contains(trust) && PublishedFilter.SourceRights.Contains(rights)
                        && PublishedFilter.SourceVisibilities.Contains(visibility);
            Assert.Equal(PublicationPolicy.SourceIsPublishable(status, trust, rights, visibility), inSql);
        }
    }

    [Fact]
    public void Listing_lists_agree_with_publication_policy_for_every_combination()
    {
        foreach (var e in Enum.GetValues<Eligibility>())
        foreach (var r in Enum.GetValues<RightsState>())
        foreach (var l in Enum.GetValues<LinkState>())
        {
            var inSql = PublishedFilter.Eligibilities.Contains(e) && PublishedFilter.LinkRights.Contains(r) && PublishedFilter.LinkStates.Contains(l);
            Assert.Equal(PublicationPolicy.ListingIsPublishable(e, r, l), inSql);
        }
    }

    [Fact]
    public void Sql_matches_the_catalog_reader_rules()
    {
        Assert.Equal([SourceStatus.Active, SourceStatus.Degraded, SourceStatus.Offline], PublishedFilter.SourceStatuses);
        Assert.Equal("s.Status IN ('Active','Degraded','Offline') AND s.TrustState IN ('Unreviewed','PublisherVerified','CommunityReviewed') " +
                     "AND s.RightsState IN ('Permitted') AND s.Visibility IN ('Listed')", PublishedFilter.Source("s"));
        var listing = PublishedFilter.Listing("x_");
        Assert.Contains("x_vs.Eligibility IN ('Eligible')", listing, StringComparison.Ordinal);
        Assert.Contains("(x_vs.AbsentSince IS NULL OR x_vs.AbsentSince > @grace)", listing, StringComparison.Ordinal);
        Assert.Contains("x_l.State IN ('Unknown','Available','Unavailable')", listing, StringComparison.Ordinal);
        Assert.Contains("x_l.RightsState IN ('Unknown','Permitted')", listing, StringComparison.Ordinal);
        Assert.StartsWith("a.MergedIntoId IS NULL AND (EXISTS", PublishedFilter.AppPublished("a"), StringComparison.Ordinal);
    }

    [Fact]
    public void Grace_uses_catalog_option()
    {
        var now = new DateTimeOffset(2026, 12, 10, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(new DateTime(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc),
            PublishedFilter.Grace(now, new IPAHub.Infrastructure.Persistence.CatalogOptions { AbsentGraceDays = 7 }));
    }
}

public class SubmissionValidationTests
{
    [Fact]
    public void Accepts_https_and_canonicalizes()
    {
        var v = PublicSubmissions.Validate(new SubmitSourceRequest(" HTTPS://Repo.Example.COM:443/a.json?x=1#frag ", "  my   note ", "me@example.com", true));
        Assert.Equal("https://repo.example.com/a.json?x=1", v.CanonicalUrl);
        Assert.Equal(UrlCanonicalizer.Hash(v.CanonicalUrl), v.UrlHash);
        Assert.Contains("Note: my note", v.Evidence, StringComparison.Ordinal);
        Assert.Contains("Contact: me@example.com", v.Evidence, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://repo.example.com/a.json")]
    [InlineData("ftp://repo.example.com/a.json")]
    [InlineData("https://user:pw@repo.example.com/a.json")]
    [InlineData("https://127.0.0.1/a.json")]
    [InlineData("https://10.1.2.3/a.json")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://100.64.0.1/a.json")]
    [InlineData("https://[::1]/a.json")]
    [InlineData("https://localhost/a.json")]
    [InlineData("https://api.localhost/a.json")]
    [InlineData("not a url")]
    [InlineData("")]
    [InlineData(null)]
    public void Rejects_unsafe_or_invalid_urls(string? url) =>
        Assert.Equal("url", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new SubmitSourceRequest(url!, null, null, true))).Parameter);

    [Fact]
    public void Public_ip_literal_is_allowed() =>
        Assert.Equal("https://8.8.8.8/a.json", PublicSubmissions.Validate(new SubmitSourceRequest("https://8.8.8.8/a.json", null, null, true)).CanonicalUrl);

    [Fact]
    public void Requires_rights_confirmation_and_body()
    {
        Assert.Equal("rightsConfirmed",
            Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new SubmitSourceRequest("https://a.example.com/x", null, null, false))).Parameter);
        Assert.Equal("body", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate((SubmitSourceRequest?)null)).Parameter);
        Assert.Equal("note", Assert.Throws<QueryValidationException>(() =>
            PublicSubmissions.Validate(new SubmitSourceRequest("https://a.example.com/x", new string('n', 1001), null, true))).Parameter);
    }

    [Fact]
    public void Reports_validate_allowlists_and_lengths()
    {
        var ok = PublicSubmissions.Validate(new ReportRequest("Broken_Link", "Download", 3, "  This link 404s  ", null));
        Assert.Equal(("broken_link", "download", (long?)3, "This link 404s"), (ok.Kind, ok.TargetType, ok.TargetId, ok.Message));
        Assert.Null(PublicSubmissions.Validate(new ReportRequest("other", "application", null, "General correction text", null)).TargetId);

        Assert.Equal("kind", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest("spam", "application", 1, "long enough text", null))).Parameter);
        Assert.Equal("kind", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest(null!, "application", 1, "long enough text", null))).Parameter);
        Assert.Equal("targetType", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest("abuse", "user", 1, "long enough text", null))).Parameter);
        Assert.Equal("targetId", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest("abuse", "source", 0, "long enough text", null))).Parameter);
        Assert.Equal("message", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest("abuse", "source", 1, "   short    ", null))).Parameter);
        Assert.Equal("message", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest("abuse", "source", 1, new string('m', 4001), null))).Parameter);
        Assert.Equal(4000, PublicSubmissions.Validate(new ReportRequest("abuse", "source", 1, new string('m', 4000), null)).Message.Length);
        Assert.Equal("contact", Assert.Throws<QueryValidationException>(() => PublicSubmissions.Validate(new ReportRequest("abuse", "source", 1, "long enough text", new string('c', 201)))).Parameter);
    }
}

public class ReporterHasherTests
{
    private static readonly IPAddress Ip = IPAddress.Parse("203.0.113.9");

    [Fact]
    public void Same_client_same_day_same_hash_and_no_ip_in_output()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero));
        var h = new ReporterHasher(Options.Create(new ReportOptions { Salt = "configured" }), clock);
        var a = h.Hash(Ip);
        clock.Advance(TimeSpan.FromHours(20));
        Assert.Equal(a, h.Hash(Ip));
        Assert.Matches("^[0-9a-f]{64}$", a);
        Assert.DoesNotContain("203", a, StringComparison.Ordinal);
        Assert.NotEqual(a, h.Hash(IPAddress.Parse("203.0.113.10")));
        Assert.Equal(a, h.Hash(Ip.MapToIPv6()));
        Assert.Matches("^[0-9a-f]{64}$", h.Hash(null));
    }

    [Fact]
    public void Different_days_are_unlinkable()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 23, 0, 0, TimeSpan.Zero));
        var h = new ReporterHasher(Options.Create(new ReportOptions { Salt = "configured" }), clock);
        var day1 = h.Hash(Ip);
        clock.Advance(TimeSpan.FromHours(2));
        Assert.NotEqual(day1, h.Hash(Ip));
    }

    [Fact]
    public void Configured_salt_is_stable_across_instances_random_salt_is_not()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.Zero));
        Assert.Equal(new ReporterHasher(Options.Create(new ReportOptions { Salt = "s" }), clock).Hash(Ip),
            new ReporterHasher(Options.Create(new ReportOptions { Salt = "s" }), clock).Hash(Ip));
        Assert.NotEqual(new ReporterHasher(Options.Create(new ReportOptions()), clock).Hash(Ip),
            new ReporterHasher(Options.Create(new ReportOptions()), clock).Hash(Ip));
    }
}

public class RepositoryNamesTests
{
    [Theory]
    [InlineData("repo.json", "altstore", "all", "repo", "All apps")]
    [InlineData("repo.sidestore.json", "sidestore", "all", "repo.sidestore", "SideStore")]
    [InlineData("repo.games.json", "altstore", "games", "repo.games", "Games")]
    [InlineData("repo.lite.json", "altstore", "lite", "repo.lite", "Lite (1000 most recently updated)")]
    [InlineData("sources.json", "sources", "all", "sources", "Source list")]
    public void Keys_and_titles(string path, string format, string filter, string key, string title)
    {
        Assert.Equal(key, RepositoryNames.Key(path));
        Assert.Equal(title, RepositoryNames.Title(format, filter));
        Assert.False(string.IsNullOrWhiteSpace(RepositoryNames.Description(format, filter)));
    }
}

public class StatusAndSubmissionContractTests
{
    private static readonly System.Text.Json.JsonSerializerOptions Web = new(System.Text.Json.JsonSerializerDefaults.Web);

    private static StatusDto Status() =>
        new("ok", "ok", null, 7, null, 0, null, 1, 0, 0, new DateTimeOffset(2026, 12, 17, 0, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Status_commit_is_an_optional_trailing_field_reported_as_null_when_unknown()
    {
        Assert.Null(Status().Commit);
        using var unset = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(Status(), Web));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, unset.RootElement.GetProperty("commit").ValueKind);
        using var set = System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(Status() with { Commit = "0123456789ab" }, Web));
        Assert.Equal("0123456789ab", set.RootElement.GetProperty("commit").GetString());
    }

    [Fact]
    public void Every_accepted_submission_gets_one_neutral_state_and_message()
    {
        // One answer for new and repeated submissions, true whatever an earlier review decided; never an internal state.
        Assert.DoesNotContain(PublicSubmissions.ReceivedState, Enum.GetNames<CandidateState>());
        foreach (var word in new[] { "awaiting", "rejected", "duplicate", "registered", "approved" })
            Assert.DoesNotContain(word, PublicSubmissions.ReceivedMessage, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([nameof(SubmitOutcome.Created), nameof(SubmitOutcome.ExistingCandidate), nameof(SubmitOutcome.ListedSource)],
            Enum.GetNames<SubmitOutcome>());
    }
}
