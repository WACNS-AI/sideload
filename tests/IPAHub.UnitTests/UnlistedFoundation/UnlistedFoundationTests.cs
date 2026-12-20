using System.Text.RegularExpressions;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication.PrivateFeed;
using IPAHub.Contracts;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;

namespace IPAHub.UnitTests.UnlistedFoundation;

/// <summary>The visibility model of unlisted sources: the enum's fail-closed zero value and the public rule.</summary>
public class SourceVisibilityRuleTests
{
    [Fact]
    public void The_zero_value_is_Unlisted_so_a_missing_or_unknown_value_hides_the_source()
    {
        Assert.Equal(SourceVisibility.Unlisted, default(SourceVisibility));
        Assert.Equal(0, (int)SourceVisibility.Unlisted);
        Assert.Equal(SourceVisibility.Unlisted, EnumText.Parse<SourceVisibility>(null));
        Assert.Equal(SourceVisibility.Unlisted, EnumText.Parse<SourceVisibility>(""));
        Assert.Equal(SourceVisibility.Unlisted, EnumText.Parse<SourceVisibility>("Public"));
        Assert.Equal(SourceVisibility.Unlisted, EnumText.Parse<SourceVisibility>("7"));
        Assert.Equal(SourceVisibility.Listed, EnumText.Parse<SourceVisibility>("Listed"));
        Assert.Equal(SourceVisibility.Unlisted, EnumText.Parse<SourceVisibility>("Unlisted"));
    }

    [Fact]
    public void A_record_built_in_code_is_Listed_and_carries_no_token()
    {
        var record = new SourceRecord { Name = "x", CanonicalUrl = "https://example.com/x.json" };
        Assert.Equal(SourceVisibility.Listed, record.Visibility);
        Assert.Null(record.FeedTokenPrefix);
        Assert.Null(record.FeedTokenCreatedAt);
    }

    [Fact]
    public void The_policy_truth_table_over_every_combination()
    {
        var publishable = 0;
        var privateFeed = 0;
        foreach (var status in Enum.GetValues<SourceStatus>())
        foreach (var trust in Enum.GetValues<TrustState>())
        foreach (var rights in Enum.GetValues<RightsState>())
        {
            var rule = status is SourceStatus.Active or SourceStatus.Degraded or SourceStatus.Offline
                       && trust is not (TrustState.Quarantined or TrustState.Blocked)
                       && rights == RightsState.Permitted;
            Assert.Equal(rule, PublicationPolicy.SourceMeetsRightsRule(status, trust, rights));
            foreach (var visibility in Enum.GetValues<SourceVisibility>())
            {
                var isPublic = PublicationPolicy.SourceIsPublishable(status, trust, rights, visibility);
                var isPrivate = PublicationPolicy.SourceMayServePrivateFeed(status, trust, rights, visibility);
                Assert.Equal(rule && visibility == SourceVisibility.Listed, isPublic);
                Assert.Equal(rule && visibility == SourceVisibility.Unlisted, isPrivate);
                Assert.False(isPublic && isPrivate);
                if (isPublic) publishable++;
                if (isPrivate) privateFeed++;
            }
        }

        // Same number of combinations on both sides: unlisted changes visibility only, never the rights rule.
        Assert.True(publishable > 0);
        Assert.Equal(publishable, privateFeed);
    }

    [Fact]
    public void A_value_outside_the_enum_is_neither_public_nor_private()
    {
        var unknown = (SourceVisibility)7;
        Assert.False(PublicationPolicy.SourceIsPublishable(SourceStatus.Active, TrustState.Unreviewed, RightsState.Permitted, unknown));
        Assert.False(PublicationPolicy.SourceMayServePrivateFeed(SourceStatus.Active, TrustState.Unreviewed, RightsState.Permitted, unknown));
    }

    [Fact]
    public void The_sql_predicate_requires_Listed()
    {
        Assert.Equal([SourceVisibility.Listed], PublishedFilter.SourceVisibilities);
        var sql = PublishedFilter.Source("zz");
        Assert.Contains("zz.Visibility IN ('Listed')", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("Unlisted", sql, StringComparison.Ordinal);
        // Every query built on the published listing joins carries it.
        Assert.Contains("x_s.Visibility IN ('Listed')", PublishedFilter.Listing("x_"), StringComparison.Ordinal);
        Assert.Contains(".Visibility IN ('Listed')", PublishedFilter.AppPublished("a"), StringComparison.Ordinal);
    }

    [Fact]
    public void The_placeholder_condition_names_all_three_shared_rows()
    {
        Assert.Equal("a.UnlistedOnly = 0 AND v.UnlistedOnly = 0 AND ver.UnlistedOnly = 0", SourceVisibilityTransitions.NoPlaceholderSql);
    }

    [Fact]
    public void Contract_names_match_the_enum()
    {
        Assert.Equal(Enum.GetNames<SourceVisibility>().Order(), SourceVisibilities.All.Order());
        Assert.Equal([SourceVisibilities.Listed, SourceVisibilities.Unlisted], SourceVisibilities.All);
        Assert.Equal(nameof(SourceVisibility.Listed), SourceVisibilities.Listed);
        Assert.Equal(nameof(SourceVisibility.Unlisted), SourceVisibilities.Unlisted);
    }

    [Fact]
    public void Admin_dtos_default_to_Listed_without_a_feed()
    {
        var dto = new AdminSourceDto(1, "n", "https://example.com/r.json", "AltStore", "Active", "Unreviewed", "Permitted", null, "Normal", null,
            null, null, null, null, 0, 0, null, DateTimeOffset.UnixEpoch);
        Assert.Equal(SourceVisibilities.Listed, dto.Visibility);
        Assert.Null(dto.PrivateFeed);
        Assert.Null(new CreateSourceRequest("https://example.com/r.json", null, null, "reason").Visibility);
        Assert.Null(new ApproveCandidateRequest("reason", "Permitted", null, null, null).Visibility);
        Assert.Null(new UpdateSourceRequest(null, null, null, null, null, null, null, null, "reason").Visibility);
    }

    [Fact]
    public void The_created_feed_answer_never_prints_the_token_or_its_urls()
    {
        var token = PrivateFeedToken.Generate().Token;
        var feeds = PrivateFeedRoutes.Links("https://hub.test", token).Select(l => new PrivateFeedLinkDto(l.Installer, l.Url, l.AddLink)).ToList();
        var dto = new PrivateFeedCreatedDto(5, token, PrivateFeedToken.PrefixOf(token), DateTimeOffset.UnixEpoch, true, feeds);
        var text = dto.ToString();
        Assert.DoesNotContain(token, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(token[PrivateFeedToken.PrefixLength..], text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("/private/", text, StringComparison.Ordinal);
        Assert.Contains("SourceId = 5", text, StringComparison.Ordinal);
        Assert.Contains(PrivateFeedToken.PrefixOf(token), text, StringComparison.Ordinal);
        Assert.DoesNotContain(token, PrivateFeedToken.Generate().ToString(), StringComparison.Ordinal);
        var generated = PrivateFeedToken.Generate();
        Assert.DoesNotContain(generated.Token, generated.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(generated.Hash, generated.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void The_admin_dto_and_audit_view_show_the_prefix_and_time_only()
    {
        var created = new DateTimeOffset(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);
        var record = new SourceRecord
        {
            Id = 3, Name = "n", CanonicalUrl = "https://example.com/r.json", Visibility = SourceVisibility.Unlisted,
            FeedTokenPrefix = "ihf_0123abcd", FeedTokenCreatedAt = created,
        };
        var dto = InvokeToDto(record);
        Assert.Equal(SourceVisibilities.Unlisted, dto.Visibility);
        Assert.Equal(new PrivateFeedInfoDto("ihf_0123abcd", created), dto.PrivateFeed);
        Assert.Null(InvokeToDto(record with { FeedTokenPrefix = null, FeedTokenCreatedAt = null }).PrivateFeed);
        Assert.Equal(SourceVisibilities.Listed, InvokeToDto(record with { Visibility = SourceVisibility.Listed }).Visibility);

        var audit = System.Text.Json.JsonSerializer.Serialize(InvokeAuditView(record));
        Assert.Contains("\"Visibility\":\"Unlisted\"", audit, StringComparison.Ordinal);
        Assert.Contains("\"FeedToken\":\"ihf_0123abcd\"", audit, StringComparison.Ordinal);
    }

    private static AdminSourceDto InvokeToDto(SourceRecord s) => AdminSupport.ToDto(s);

    private static object InvokeAuditView(SourceRecord s) => AdminSupport.AuditView(s);
}

/// <summary>The private feed token: format, hashing, normalisation and log redaction.</summary>
public partial class PrivateFeedTokenTests
{
    [GeneratedRegex("^ihf_[0-9a-f]{64}$")]
    private static partial Regex TokenShape();

    [Fact]
    public void Generate_makes_a_marked_lower_case_hex_token_and_what_is_stored_of_it()
    {
        Assert.Equal("ihf_", PrivateFeedToken.Marker);
        Assert.Equal(32, PrivateFeedToken.RandomBytes);
        Assert.Equal(68, PrivateFeedToken.Length);
        Assert.Equal(12, PrivateFeedToken.PrefixLength);
        Assert.Equal("ihf_[redacted]", PrivateFeedToken.Redacted);

        var g = PrivateFeedToken.Generate();
        Assert.Matches(TokenShape(), g.Token);
        Assert.Equal(PrivateFeedToken.Length, g.Token.Length);
        Assert.Equal(PrivateFeedToken.Hash(g.Token), g.Hash);
        Assert.Equal(g.Token[..12], g.Prefix);
        Assert.Equal(g.Prefix, PrivateFeedToken.PrefixOf(g.Token));
        Assert.True(PrivateFeedToken.TryNormalize(g.Token, out var normalized));
        Assert.Equal(g.Token, normalized);
    }

    [Fact]
    public void Generated_tokens_do_not_repeat()
    {
        var tokens = Enumerable.Range(0, 2000).Select(_ => PrivateFeedToken.Generate().Token).ToList();
        Assert.Equal(tokens.Count, tokens.Distinct(StringComparer.Ordinal).Count());
        // Not a constant pattern: every hex position takes more than one value across the draws.
        for (var i = PrivateFeedToken.Marker.Length; i < PrivateFeedToken.Length; i++)
            Assert.True(tokens.Select(t => t[i]).Distinct().Count() > 1);
    }

    [Fact]
    public void TryNormalize_accepts_upper_case_and_refuses_anything_else()
    {
        var token = "ihf_" + new string('a', 32) + new string('7', 32);
        Assert.True(PrivateFeedToken.TryNormalize(token.ToUpperInvariant(), out var lowered));
        Assert.Equal(token, lowered);
        Assert.True(PrivateFeedToken.TryNormalize("IHF_" + token[4..], out lowered));
        Assert.Equal(token, lowered);

        string?[] bad =
        [
            null, "", token[..^1], token + "0", "ihg_" + token[4..], "ih_" + token[4..] + "0", "ihf-" + token[4..],
            token[..^1] + "g", token[..^1] + " ", " " + token[1..], token[..10] + "%41" + token[13..], "ihf_" + new string('0', 63) + "\u0661",
            token[..20] + "/" + token[21..],
        ];
        foreach (var b in bad)
        {
            Assert.False(PrivateFeedToken.TryNormalize(b, out var none));
            Assert.Equal("", none);
        }
    }

    [Fact]
    public void Hash_is_the_stable_lower_case_hex_sha256_of_the_utf8_token()
    {
        var token = "ihf_" + new string('0', 64);
        var hash = PrivateFeedToken.Hash(token);
        Assert.Matches("^[0-9a-f]{64}$", hash);
        Assert.Equal(hash, PrivateFeedToken.Hash(token));
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(token))), hash);
        Assert.NotEqual(hash, PrivateFeedToken.Hash("ihf_" + new string('0', 63) + "1"));
        // Known vector: SHA-256 of "abc".
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", PrivateFeedToken.Hash("abc"));
    }

    [Fact]
    public void Redact_replaces_tokens_inside_longer_text_and_leaves_a_display_prefix_alone()
    {
        var token = PrivateFeedToken.Generate().Token;
        var upper = PrivateFeedToken.Generate().Token.ToUpperInvariant();
        Assert.Equal("GET /private/ihf_[redacted]/altstore.json done",
            PrivateFeedToken.Redact($"GET /private/{token}/altstore.json done"));
        Assert.Equal("a ihf_[redacted] b ihf_[redacted]", PrivateFeedToken.Redact($"a {token} b {upper}"));
        Assert.Equal("xihf_[redacted]y", PrivateFeedToken.Redact($"x{token[..20]}y"));  // part of a token
        var prefix = PrivateFeedToken.PrefixOf(token);
        Assert.Equal($"token {prefix}... created", PrivateFeedToken.Redact($"token {prefix}... created"));
        Assert.Equal("ihf_[redacted]", PrivateFeedToken.Redact(token[..13]));  // 9 hex characters: more than a prefix shows
        Assert.Equal("ihf_ and ihf_xyz", PrivateFeedToken.Redact("ihf_ and ihf_xyz"));
        Assert.Equal("", PrivateFeedToken.Redact(null));
        Assert.Equal("", PrivateFeedToken.Redact(""));
        Assert.Equal("nothing here", PrivateFeedToken.Redact("nothing here"));
        Assert.DoesNotContain(token[4..], PrivateFeedToken.Redact($"{{\"url\":\"https://hub.test/private/{token}/esign.json\"}}"), StringComparison.Ordinal);
    }
}

/// <summary>The private feed URLs and add-to-installer links.</summary>
public class PrivateFeedRoutesTests
{
    private const string Token = "ihf_0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public void Path_and_url()
    {
        Assert.Equal("/private", PrivateFeedRoutes.Prefix);
        Assert.Equal("/private/{token}/{installer}.json", PrivateFeedRoutes.RouteTemplate);
        Assert.Equal("[redacted]", PrivateFeedRoutes.RedactedSegment);
        Assert.Equal($"/private/{Token}/altstore.json", PrivateFeedRoutes.Path(Token, "altstore"));
        Assert.Equal($"https://hub.test/private/{Token}/esign.json", PrivateFeedRoutes.Url("https://hub.test/", Token, "esign"));
        Assert.Equal($"https://hub.test/private/{Token}/esign.json", PrivateFeedRoutes.Url("https://hub.test", Token, "esign"));
    }

    [Theory]
    [InlineData("/private", true)]
    [InlineData("/private/", true)]
    [InlineData("/private/x/altstore.json", true)]
    [InlineData("/PRIVATE/x/altstore.json", true)]
    [InlineData("/Private", true)]
    [InlineData("/privateer", false)]
    [InlineData("/private.json", false)]
    [InlineData("/api/v1/private/x", false)]
    [InlineData("private/x", false)]
    [InlineData("/", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsPrivatePath(string? path, bool expected) => Assert.Equal(expected, PrivateFeedRoutes.IsPrivatePath(path));

    [Theory]
    [InlineData("/private/" + Token + "/altstore.json", "/private/[redacted]/altstore.json")]
    [InlineData("/PRIVATE/" + Token + "/x/y", "/private/[redacted]/x/y")]
    [InlineData("/private/" + Token, "/private/[redacted]")]
    [InlineData("/private/anything", "/private/[redacted]")]
    [InlineData("/private/", "/private/")]
    [InlineData("/private", "/private")]
    [InlineData("/custom/altstore.json", "/custom/altstore.json")]
    [InlineData("/privateer/x", "/privateer/x")]
    [InlineData(null, "")]
    public void RedactPath(string? path, string expected) => Assert.Equal(expected, PrivateFeedRoutes.RedactPath(path));

    [Fact]
    public void AddLink_per_installer()
    {
        var url = $"https://hub.test/private/{Token}/altstore.json";
        var encoded = Uri.EscapeDataString(url);
        Assert.StartsWith("https%3A%2F%2Fhub.test%2Fprivate%2F", encoded, StringComparison.Ordinal);
        Assert.Equal("altstore://source?url=" + encoded, PrivateFeedRoutes.AddLink(InstallerKeys.AltStore, url));
        Assert.Equal("sidestore://source?url=" + encoded, PrivateFeedRoutes.AddLink(InstallerKeys.SideStore, url));
        Assert.Equal("livecontainer://source?url=" + encoded, PrivateFeedRoutes.AddLink(InstallerKeys.LiveContainer, url));
        Assert.Equal("feather://source/" + url, PrivateFeedRoutes.AddLink(InstallerKeys.Feather, url));
        Assert.Equal("ksign://source/" + url, PrivateFeedRoutes.AddLink(InstallerKeys.KSign, url));
        Assert.Null(PrivateFeedRoutes.AddLink(InstallerKeys.ESign, url));
        Assert.Null(PrivateFeedRoutes.AddLink(InstallerKeys.Scarlet, url));
        Assert.Null(PrivateFeedRoutes.AddLink("trollstore", url));
        Assert.Null(PrivateFeedRoutes.AddLink("ALTSTORE", url));
    }

    [Fact]
    public void Links_follow_InstallerKeys_All()
    {
        var links = PrivateFeedRoutes.Links("https://hub.test/", Token);
        Assert.Equal(InstallerKeys.All, links.Select(l => l.Installer));
        foreach (var (installer, url, addLink) in links)
        {
            Assert.Equal($"https://hub.test/private/{Token}/{installer}.json", url);
            Assert.Equal(PrivateFeedRoutes.AddLink(installer, url), addLink);
        }

        Assert.Equal(5, links.Count(l => l.AddLink is not null));
    }
}

/// <summary>A visibility change always affects publication, whatever the rights.</summary>
public class AffectsPublicationTests
{
    private static SourceRecord Source(SourceVisibility visibility, RightsState rights = RightsState.Permitted) => new()
    {
        Id = 1, Name = "n", CanonicalUrl = "https://example.com/r.json", Status = SourceStatus.Active, TrustState = TrustState.Unreviewed,
        RightsState = rights, Visibility = visibility,
    };

    [Fact]
    public void A_visibility_change_affects_publication()
    {
        Assert.True(AdminSourceService.AffectsPublication(Source(SourceVisibility.Listed), Source(SourceVisibility.Unlisted)));
        Assert.True(AdminSourceService.AffectsPublication(Source(SourceVisibility.Unlisted), Source(SourceVisibility.Listed)));
        // Even when the source publishes nothing either way (rights unknown).
        Assert.True(AdminSourceService.AffectsPublication(Source(SourceVisibility.Listed, RightsState.Unknown),
            Source(SourceVisibility.Unlisted, RightsState.Unknown)));
        Assert.False(AdminSourceService.AffectsPublication(Source(SourceVisibility.Unlisted), Source(SourceVisibility.Unlisted)));
        Assert.False(AdminSourceService.AffectsPublication(Source(SourceVisibility.Listed), Source(SourceVisibility.Listed)));
        // A rights change of an unlisted source still counts (its private feed follows the rights rule).
        Assert.True(AdminSourceService.AffectsPublication(Source(SourceVisibility.Unlisted), Source(SourceVisibility.Unlisted, RightsState.Revoked)));
    }
}
