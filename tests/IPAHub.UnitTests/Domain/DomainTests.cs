using System.Net;
using IPAHub.Domain;
using IPAHub.Infrastructure.Http;

namespace IPAHub.UnitTests.Domain;

public class VersionOrderingTests
{
    [Theory]
    [InlineData("1.0", "1.0.1", -1)]
    [InlineData("1.10", "1.9", 1)]
    [InlineData("1.2", "1.2.0", 0)]
    [InlineData("v2.0", "2.0", 0)]
    [InlineData("1.2-beta", "1.2", -1)]
    [InlineData("1.2b1", "1.2", -1)]
    [InlineData("1.2rc1", "1.2beta3", 1)]
    [InlineData("1.2.1", "1.2-beta", 1)]
    [InlineData("", "1.0", -1)]
    [InlineData("10.0.0", "9.99.99", 1)]
    [InlineData("2024.11.3", "2024.9.30", 1)]
    [InlineData("١.٠", "1.0", 0)]
    [InlineData("١.١٠", "1.9", 1)]
    public void Compares(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(VersionOrdering.Instance.Compare(a, b)));

    [Fact]
    public void Max_picks_highest() => Assert.Equal("1.10.0", VersionOrdering.Max(["1.2", "1.10.0", "1.9", null]));

    [Fact]
    public void Survives_absurd_input() =>
        Assert.True(VersionOrdering.Instance.Compare(new string('9', 500), "1") > 0);
}

public class UrlCanonicalizerTests
{
    [Theory]
    [InlineData("HTTPS://Example.COM/Path?b=2&a=1#frag", "https://example.com/Path?b=2&a=1")]
    [InlineData("https://example.com:443", "https://example.com/")]
    [InlineData("https://example.com:8443/x", "https://example.com:8443/x")]
    [InlineData("  https://example.com/a  ", "https://example.com/a")]
    public void Canonicalizes(string raw, string expected)
    {
        Assert.True(UrlCanonicalizer.TryCanonicalize(raw, out var c));
        Assert.Equal(expected, c);
    }

    [Theory]
    [InlineData("http://example.com/")]
    [InlineData("ftp://example.com/")]
    [InlineData("https://user:pass@example.com/")]
    [InlineData("javascript:alert(1)")]
    [InlineData("/relative")]
    [InlineData("")]
    public void Rejects(string raw) => Assert.False(UrlCanonicalizer.TryCanonicalize(raw, out _));

    [Fact]
    public void Http_only_when_allowed() => Assert.True(UrlCanonicalizer.TryCanonicalize("http://example.com/", out _, allowHttp: true));

    [Fact]
    public void Redacts_query() => Assert.Equal("https://a.example/x?…", UrlCanonicalizer.Redact("https://a.example/x?token=secret"));

    [Fact]
    public void Hash_is_hex64() => Assert.Matches("^[0-9a-f]{64}$", UrlCanonicalizer.Hash("https://example.com/"));
}

public class NetworkGuardTests
{
    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.255")]
    [InlineData("192.168.1.1")]
    [InlineData("169.254.169.254")]
    [InlineData("100.64.0.1")]
    [InlineData("0.0.0.0")]
    [InlineData("224.0.0.1")]
    [InlineData("::1")]
    [InlineData("::")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    [InlineData("::ffff:127.0.0.1")]
    [InlineData("::ffff:10.0.0.1")]
    [InlineData("64:ff9b::a00:1")]
    [InlineData("2001:db8::1")]
    public void Blocks_non_public(string ip) => Assert.False(NetworkGuard.IsPublic(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("1.1.1.1")]
    [InlineData("172.32.0.1")]
    [InlineData("2606:4700:4700::1111")]
    [InlineData("::ffff:8.8.8.8")]
    [InlineData("64:ff9b::808:808")]
    public void Allows_public(string ip) => Assert.True(NetworkGuard.IsPublic(IPAddress.Parse(ip)));
}

public class PollingPolicyTests
{
    [Fact]
    public void Success_uses_tier_interval_with_jitter_bounds()
    {
        var lo = PollingPolicy.NextDelay(ActivityTier.Normal, 0, null, 0);
        var hi = PollingPolicy.NextDelay(ActivityTier.Normal, 0, null, 1);
        Assert.Equal(TimeSpan.FromMinutes(24), lo);
        Assert.Equal(TimeSpan.FromMinutes(36), hi);
    }

    [Fact]
    public void Never_below_five_minutes() =>
        Assert.True(PollingPolicy.NextDelay(ActivityTier.ExtremelyActive, 0, null, 0) >= TimeSpan.FromMinutes(5));

    [Fact]
    public void Failures_back_off_and_cap_at_24h()
    {
        var d1 = PollingPolicy.NextDelay(ActivityTier.Active, 1, null, 0.5);
        var d3 = PollingPolicy.NextDelay(ActivityTier.Active, 3, null, 0.5);
        var d20 = PollingPolicy.NextDelay(ActivityTier.Active, 20, null, 1);
        Assert.True(d3 > d1);
        Assert.True(d20 <= TimeSpan.FromHours(24));
    }

    [Fact]
    public void Retry_after_wins_when_longer() =>
        Assert.Equal(TimeSpan.FromHours(2), PollingPolicy.NextDelay(ActivityTier.Active, 1, TimeSpan.FromHours(2), 0.5));

    [Fact]
    public void Retry_after_is_capped() =>
        Assert.Equal(TimeSpan.FromHours(24), PollingPolicy.NextDelay(ActivityTier.Active, 1, TimeSpan.FromDays(30), 0.5));

    [Fact]
    public void Admin_override_is_a_floor() =>
        Assert.True(PollingPolicy.NextDelay(ActivityTier.ExtremelyActive, 0, null, 0, TimeSpan.FromHours(1)) >= TimeSpan.FromHours(1));

    [Theory]
    [InlineData(150, ActivityTier.ExtremelyActive)]
    [InlineData(20, ActivityTier.Active)]
    [InlineData(0, ActivityTier.Inactive)]
    public void Tier_from_changes(int changes, ActivityTier tier) => Assert.Equal(tier, PollingPolicy.TierFromChanges(changes, TimeSpan.FromHours(1)));

    [Fact]
    public void Old_change_is_dormant() => Assert.Equal(ActivityTier.Dormant, PollingPolicy.TierFromChanges(0, TimeSpan.FromDays(200)));
}

public class QualityScoreTests
{
    [Fact]
    public void Too_few_samples_is_unknown()
    {
        var r = QualityScore.Compute(new QualityInputs(100, 100, 100, 100, 100, 2));
        Assert.Null(r.Score);
        Assert.Equal(QualityBand.Unknown, r.Band);
    }

    [Fact]
    public void Weighted_and_banded()
    {
        var r = QualityScore.Compute(new QualityInputs(100, 100, 100, 100, 0, 10));
        Assert.Equal(90, r.Score);
        Assert.Equal(QualityBand.Excellent, r.Band);
    }

    [Fact]
    public void Unknown_components_are_renormalized()
    {
        var r = QualityScore.Compute(new QualityInputs(80, 80, null, 80, null, 10));
        Assert.Equal(80, r.Score);
        Assert.Equal(2, r.UnknownComponents);
    }

    [Fact]
    public void Three_unknowns_is_unknown() => Assert.Null(QualityScore.Compute(new QualityInputs(80, null, null, null, 50, 10)).Score);

    [Fact]
    public void Freshness_decays() => Assert.True(QualityScore.Freshness(TimeSpan.FromDays(10)) is > 0 and < 100);
}

public class SourceLifecycleTests
{
    [Fact]
    public void Single_failure_never_retires() =>
        Assert.Equal(SourceStatus.Active, SourceLifecycle.AfterFetch(SourceStatus.Active, FetchOutcome.TransientFailure, 1));

    [Fact]
    public void Repeated_failures_degrade_then_offline()
    {
        Assert.Equal(SourceStatus.Degraded, SourceLifecycle.AfterFetch(SourceStatus.Active, FetchOutcome.TransientFailure, 2));
        Assert.Equal(SourceStatus.Offline, SourceLifecycle.AfterFetch(SourceStatus.Degraded, FetchOutcome.PermanentFailure, 6));
    }

    [Fact]
    public void Recovery_returns_to_active() =>
        Assert.Equal(SourceStatus.Active, SourceLifecycle.AfterFetch(SourceStatus.Offline, FetchOutcome.NotModified, 0));

    [Theory]
    [InlineData(SourceStatus.Disabled)]
    [InlineData(SourceStatus.Quarantined)]
    [InlineData(SourceStatus.Retired)]
    [InlineData(SourceStatus.PendingApproval)]
    public void Administrative_states_are_sticky(SourceStatus s) =>
        Assert.Equal(s, SourceLifecycle.AfterFetch(s, FetchOutcome.Changed, 0));

    [Fact]
    public void Validating_success_needs_approval() =>
        Assert.Equal(SourceStatus.PendingApproval, SourceLifecycle.AfterFetch(SourceStatus.Validating, FetchOutcome.Changed, 0));
}

public class TextAndBundleTests
{
    [Fact]
    public void Cleans_whitespace_and_controls() => Assert.Equal("a b c", TextNormalizer.Clean(" a\t\u0007 b ​ c ", 100));

    [Fact]
    public void Multiline_keeps_paragraphs() => Assert.Equal("a\n\nb", TextNormalizer.Clean("a\n\n\n\nb", 100, multiline: true));

    [Fact]
    public void Truncates_with_ellipsis() => Assert.Equal(10, TextNormalizer.Clean(new string('x', 50), 10)!.Length);

    [Theory]
    [InlineData("com.example.app", true)]
    [InlineData("com.example-1.App2", true)]
    [InlineData("com.example.my_app", true)]
    [InlineData("noperiod", false)]
    [InlineData("com..double", false)]
    [InlineData("com.example.app/../x", false)]
    [InlineData("", false)]
    public void Bundle_ids(string id, bool ok) => Assert.Equal(ok, BundleIdentifier.IsValid(id));
}
