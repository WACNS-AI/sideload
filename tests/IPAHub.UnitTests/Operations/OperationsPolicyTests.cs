using System.Net;
using IPAHub.Domain;
using IPAHub.Infrastructure.Operations;

namespace IPAHub.UnitTests.Operations;

public sealed class DownloadCheckPolicyTests
{
    [Theory]
    [InlineData(1L)]
    [InlineData(42L)]
    [InlineData(987654321L)]
    public void Available_link_is_rechecked_about_a_day_later(long linkId)
    {
        var d = DownloadCheckPolicy.NextDelay(LinkState.Available, 0, linkId);
        Assert.InRange(d, TimeSpan.FromHours(23), TimeSpan.FromHours(25));
        Assert.Equal(d, DownloadCheckPolicy.NextDelay(LinkState.Available, 0, linkId)); // deterministic per link
    }

    [Fact]
    public void Jitter_spreads_links_apart()
    {
        var delays = Enumerable.Range(1, 50).Select(i => DownloadCheckPolicy.NextDelay(LinkState.Available, 0, i)).Distinct().Count();
        Assert.True(delays > 10);
    }

    [Theory]
    [InlineData(1, 6)]
    [InlineData(2, 12)]
    [InlineData(3, 24)]
    [InlineData(4, 48)]
    [InlineData(5, 96)]
    public void Failures_back_off_exponentially_from_six_hours(int failures, double expectedHours)
    {
        var d = DownloadCheckPolicy.NextDelay(LinkState.Unavailable, failures, 7);
        Assert.InRange(d.TotalHours, expectedHours * 0.9 - 0.001, expectedHours * 1.1 + 0.001);
    }

    [Theory]
    [InlineData(6)]
    [InlineData(10)]
    [InlineData(1000)]
    public void Backoff_is_capped_at_seven_days(int failures)
    {
        foreach (var id in new long[] { 1, 2, 3, 99, 12345 })
            Assert.True(DownloadCheckPolicy.NextDelay(LinkState.Expired, failures, id) <= TimeSpan.FromDays(7));
        Assert.True(DownloadCheckPolicy.NextDelay(LinkState.Expired, 1000, 1) >= TimeSpan.FromDays(6));
    }

    /// <summary>Regression: an inconclusive probe (timeout, 429, 5xx, no free local fetch slot) counted as a failure and
    /// pushed the link into the 6 h → 7 days failure backoff.</summary>
    [Fact]
    public void Unknown_is_neutral_failures_count_and_available_resets()
    {
        Assert.Equal(2, DownloadCheckPolicy.FailuresAfter(LinkState.Unknown, 2));
        Assert.Equal(0, DownloadCheckPolicy.FailuresAfter(LinkState.Unknown, 0));
        Assert.Equal(0, DownloadCheckPolicy.FailuresAfter(LinkState.Unknown, -3));
        Assert.Equal(1, DownloadCheckPolicy.FailuresAfter(LinkState.Unavailable, 0));
        Assert.Equal(4, DownloadCheckPolicy.FailuresAfter(LinkState.Expired, 3));
        Assert.Equal(0, DownloadCheckPolicy.FailuresAfter(LinkState.Available, 9));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 4)]
    [InlineData(5, 16)]
    [InlineData(6, 24)]
    [InlineData(50, 24)]
    public void Unknown_retries_soon_and_backs_off_to_a_day(int consecutiveUnknown, double expectedHours)
    {
        foreach (var id in new long[] { 1, 7, 99, 12345 })
        {
            var d = DownloadCheckPolicy.UnknownDelay(consecutiveUnknown, id);
            Assert.InRange(d.TotalHours, expectedHours * 0.9 - 0.001, expectedHours * 1.1 + 0.001);
            Assert.Equal(d, DownloadCheckPolicy.NextDelay(LinkState.Unknown, consecutiveUnknown, id));
        }
    }

    [Fact]
    public void Local_queue_timeout_retries_within_minutes()
    {
        foreach (var id in Enumerable.Range(1, 200))
            Assert.InRange(DownloadCheckPolicy.LocalQueueDelay(id), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15));
        Assert.True(Enumerable.Range(1, 50).Select(i => DownloadCheckPolicy.LocalQueueDelay(i)).Distinct().Count() > 10);
    }

    [Theory]
    [InlineData(LinkState.Available, LinkState.Expired, true)]
    [InlineData(LinkState.Unknown, LinkState.Blocked, true)]
    [InlineData(LinkState.Expired, LinkState.Available, true)]
    [InlineData(LinkState.Available, LinkState.Unavailable, false)]
    [InlineData(LinkState.Unknown, LinkState.Available, false)]
    [InlineData(LinkState.Expired, LinkState.Blocked, false)]
    public void Publication_changes_only_across_the_publishable_boundary(LinkState before, LinkState after, bool expected) =>
        Assert.Equal(expected, DownloadCheckPolicy.ChangesPublication(before, after));

    /// <summary>Regression: Available → Unavailable stays publishable, so the catalog was never marked dirty although the
    /// exporter prefers an Available link per version and the exported URL changes when the version has another link.</summary>
    [Theory]
    [InlineData(LinkState.Available, LinkState.Unavailable, true)]
    [InlineData(LinkState.Unknown, LinkState.Available, true)]
    [InlineData(LinkState.Unavailable, LinkState.Available, true)]
    [InlineData(LinkState.Available, LinkState.Available, false)]
    [InlineData(LinkState.Unknown, LinkState.Unavailable, false)]
    [InlineData(LinkState.Available, LinkState.Expired, false)] // across the boundary: ChangesPublication covers it
    [InlineData(LinkState.Blocked, LinkState.Available, false)]
    public void Moves_into_or_out_of_available_may_change_the_exported_link(LinkState before, LinkState after, bool expected) =>
        Assert.Equal(expected, DownloadCheckPolicy.MayChangeExportedLink(before, after));

    [Fact]
    public void Links_that_cannot_be_checked_are_parked_for_a_spread_interval()
    {
        foreach (var id in Enumerable.Range(1, 3000).Select(i => (long)i))
        {
            // Retired links too: a link listed again is exported at once with its frozen state, so it must not wait a week.
            Assert.InRange(DownloadCheckPolicy.ParkDelay(true, id), TimeSpan.FromHours(24) * 0.9, TimeSpan.FromHours(24) * 1.1);
            Assert.InRange(DownloadCheckPolicy.ParkDelay(false, id), TimeSpan.FromHours(24) * 0.9, TimeSpan.FromHours(24) * 1.1);
        }

        Assert.True(Enumerable.Range(1, 100).Select(i => DownloadCheckPolicy.ParkDelay(false, i)).Distinct().Count() > 50);
        // The integer formula the scan's UPDATE uses: seconds * (9000 + id MOD 2001) DIV 10000.
        Assert.Equal(86_400L * (9000 + 1234) / 10000, DownloadCheckPolicy.ParkSeconds(86_400, 1234));
        Assert.Equal(86_400L * (9000 + 5) / 10000, DownloadCheckPolicy.ParkSeconds(86_400, 2006));
        Assert.Equal(TimeSpan.FromSeconds(DownloadCheckPolicy.ParkSeconds(86_400, 42)), DownloadCheckPolicy.ParkDelay(true, 42));
        Assert.Equal(DownloadCheckPolicy.Healthy, DownloadCheckPolicy.RetiredRecheck);
    }
}

public sealed class DiskPressureTests
{
    [Theory]
    [InlineData(0, DiskLevel.Normal)]
    [InlineData(74.9, DiskLevel.Normal)]
    [InlineData(75, DiskLevel.Warning)]
    [InlineData(84.9, DiskLevel.Warning)]
    [InlineData(85, DiskLevel.Major)]
    [InlineData(94.9, DiskLevel.Major)]
    [InlineData(95, DiskLevel.Critical)]
    [InlineData(100, DiskLevel.Critical)]
    public void High_water_marks(double used, DiskLevel expected) => Assert.Equal(expected, DiskPressure.LevelOf(used));

    [Fact]
    public void Nonessential_work_pauses_from_85_percent_and_not_when_unknown()
    {
        Assert.False(DiskPressure.PausesNonessentialWork(new DiskUsageSample(1000, 160))); // 84 %
        Assert.True(DiskPressure.PausesNonessentialWork(new DiskUsageSample(1000, 150))); // 85 %
        Assert.False(DiskPressure.PausesNonessentialWork((DiskUsageSample?)null));
    }

    [Fact]
    public void Used_percent_is_computed_from_total_and_free()
    {
        Assert.Equal(75.0, new DiskUsageSample(400, 100).UsedPercent);
        Assert.Equal(0, new DiskUsageSample(0, 0).UsedPercent);
    }

    [Theory]
    [InlineData(50, null)]
    [InlineData(80, IncidentSeverity.Warning)]
    [InlineData(90, IncidentSeverity.Major)]
    [InlineData(97, IncidentSeverity.Critical)]
    public void Disk_incident_severity_follows_the_marks(double used, IncidentSeverity? expected)
    {
        var total = 1000L;
        var free = (long)(total * (100 - used) / 100);
        var c = HealthMonitor.DiskCondition(new DiskUsageSample(total, free));
        Assert.Equal(expected, c?.Severity);
        if (c is not null)
        {
            Assert.Equal(IncidentKinds.DiskUsage, c.DedupKey);
            Assert.Equal(used >= 85, c.Title.Contains("paused", StringComparison.Ordinal));
            // From 95 % source fetching and publication stop too, and the incident says so.
            Assert.Equal(used >= 95, c.Title.Contains("source fetching, scheduled publication", StringComparison.Ordinal));
            Assert.Equal(used >= 95, c.Title.Contains("takedowns still publish", StringComparison.Ordinal));
            Assert.Equal(used >= 95, c.Evidence!.Contains("\"fetchAndPublicationPaused\":true", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(94.9, false)]
    [InlineData(95, true)]
    [InlineData(99, true)]
    public void Fetching_and_publication_stop_at_the_critical_mark(double used, bool expected)
    {
        var free = (long)Math.Round(10_000 * (100 - used) / 100);
        Assert.Equal(expected, HealthMonitor.StopsWrites(new DiskUsageSample(10_000, free)));
    }

    [Fact]
    public void Unknown_disk_usage_stops_no_writes() => Assert.False(HealthMonitor.StopsWrites(null));
}

public sealed class IncidentPlannerTests
{
    private static readonly IReadOnlySet<string> All = new HashSet<string>
    {
        IncidentKinds.SourceFailing, IncidentKinds.DiskUsage, IncidentKinds.DeadJobs, IncidentKinds.BackupStale, IncidentKinds.PublicationStale,
    };

    private static IncidentCondition Cond(string key, IncidentSeverity s = IncidentSeverity.Warning, string kind = IncidentKinds.SourceFailing) =>
        new(kind, key, s, "t " + key, null);

    [Fact]
    public void New_conditions_open_incidents()
    {
        var plan = IncidentPlanner.Plan([], [Cond("source_failing:1"), Cond("source_failing:2")], All);
        Assert.Equal(2, plan.Open.Count);
        Assert.Empty(plan.Update);
        Assert.Empty(plan.Resolve);
    }

    [Fact]
    public void A_condition_that_still_holds_updates_instead_of_opening_again()
    {
        var open = new[] { new OpenIncident(10, IncidentKinds.SourceFailing, "source_failing:1", IncidentSeverity.Warning) };
        var plan = IncidentPlanner.Plan(open, [Cond("source_failing:1")], All);
        Assert.Empty(plan.Open);
        var u = Assert.Single(plan.Update);
        Assert.Equal(10, u.Id);
        Assert.False(u.Escalated);
    }

    [Fact]
    public void Higher_severity_is_an_escalation_and_duplicates_collapse_to_the_worst()
    {
        var open = new[] { new OpenIncident(5, IncidentKinds.DiskUsage, "disk_usage", IncidentSeverity.Warning) };
        var plan = IncidentPlanner.Plan(open,
            [Cond("disk_usage", IncidentSeverity.Major, IncidentKinds.DiskUsage), Cond("disk_usage", IncidentSeverity.Critical, IncidentKinds.DiskUsage)], All);
        var u = Assert.Single(plan.Update);
        Assert.True(u.Escalated);
        Assert.Equal(IncidentSeverity.Critical, u.Condition.Severity);
    }

    [Fact]
    public void Cleared_conditions_resolve_but_only_for_evaluated_kinds()
    {
        var open = new[]
        {
            new OpenIncident(1, IncidentKinds.SourceFailing, "source_failing:1", IncidentSeverity.Warning),
            new OpenIncident(2, IncidentKinds.DiskUsage, "disk_usage", IncidentSeverity.Major),
        };
        var evaluated = new HashSet<string> { IncidentKinds.SourceFailing }; // disk could not be measured
        var plan = IncidentPlanner.Plan(open, [], evaluated);
        Assert.Equal(1, Assert.Single(plan.Resolve).Id);
    }

    [Fact]
    public void Duplicate_open_incidents_fold_into_the_oldest()
    {
        var open = new[]
        {
            new OpenIncident(7, IncidentKinds.DeadJobs, "dead_jobs", IncidentSeverity.Warning),
            new OpenIncident(3, IncidentKinds.DeadJobs, "dead_jobs", IncidentSeverity.Warning),
        };
        var plan = IncidentPlanner.Plan(open, [Cond("dead_jobs", kind: IncidentKinds.DeadJobs)], All);
        Assert.Equal(3, Assert.Single(plan.Update).Id);
        Assert.Equal(7, Assert.Single(plan.Resolve).Id);
    }
}

public sealed class QualityInputsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Components_are_shares_of_observations()
    {
        var i = QualityInputsCalculator.From(new FetchStats(10, 8, 6, 1), new LinkStats(3, 1, 0), new ProvenanceStats(4, 1), Now.AddHours(-2), Now);
        Assert.Equal(80, i.Availability);
        Assert.Equal(100, i.Freshness);
        Assert.Equal(85.7, i.MetadataValidity);
        Assert.Equal(75, i.LinkAvailability);
        Assert.Equal(25, i.ProvenanceCompleteness);
        Assert.Equal(10, i.SampleCount);
    }

    [Fact]
    public void No_observations_means_unknown_not_zero()
    {
        var i = QualityInputsCalculator.From(new FetchStats(0, 0, 0, 0), new LinkStats(0, 0, 0), new ProvenanceStats(0, 0), null, Now);
        Assert.Null(i.Availability);
        Assert.Null(i.Freshness);
        Assert.Null(i.MetadataValidity);
        Assert.Null(i.LinkAvailability);
        Assert.Null(i.ProvenanceCompleteness);
        Assert.Null(QualityScore.Compute(i).Score);
    }

    [Fact]
    public void Expired_links_count_against_availability_and_unknown_links_are_ignored()
    {
        var i = QualityInputsCalculator.From(new FetchStats(5, 5, 5, 0), new LinkStats(1, 1, 2), new ProvenanceStats(1, 1), Now, Now);
        Assert.Equal(25, i.LinkAvailability);
    }

    [Fact]
    public void Freshness_decays_with_age_of_last_success()
    {
        var i = QualityInputsCalculator.From(new FetchStats(5, 0, 0, 0), new LinkStats(0, 0, 0), new ProvenanceStats(0, 0), Now.AddDays(-30), Now);
        Assert.Equal(0, i.Freshness);
        Assert.Equal(0, i.Availability);
    }

    [Theory]
    [InlineData(null, null, false)]
    [InlineData(null, 85.0, true)]
    [InlineData(85.0, 88.0, false)]
    [InlineData(85.0, 91.0, true)]
    [InlineData(61.0, null, true)]
    public void Band_change_detection(double? before, double? after, bool expected) =>
        Assert.Equal(expected, QualityInputsCalculator.BandChanged(before, after));
}

public sealed class NotificationTextTests
{
    [Fact]
    public void Urls_lose_query_strings_and_fragments()
    {
        var s = NotificationText.Sanitize("see https://cdn.example.com/a/b.ipa?X-Amz-Signature=secret&token=abc#frag now", 500);
        Assert.Equal("see https://cdn.example.com/a/b.ipa now", s);
        Assert.DoesNotContain("secret", s, StringComparison.Ordinal);
    }

    [Fact]
    public void Control_and_invisible_characters_are_removed()
    {
        var s = NotificationText.Sanitize("a\u0000b\u202Ec\u200Bd\te\r\nf", 100);
        Assert.Equal("abcd e \nf", s);
    }

    [Fact]
    public void Text_is_capped()
    {
        var s = NotificationText.Sanitize(new string('x', 5000), NotificationText.DiscordMax);
        Assert.Equal(NotificationText.DiscordMax, s.Length);
        Assert.EndsWith("…", s, StringComparison.Ordinal);
    }

    [Fact]
    public void Incident_message_has_only_generated_fields()
    {
        var (title, body) = NotificationText.ForIncident(NotificationEvents.IncidentOpened, IncidentKinds.DiskUsage, IncidentSeverity.Major,
            "Storage disk 90.0% used https://x.example/p?sig=1", new DateTimeOffset(2026, 12, 17, 8, 5, 0, TimeSpan.Zero));
        Assert.StartsWith("[IPAHub] Major incident open:", title, StringComparison.Ordinal);
        Assert.Contains("2026-12-17 08:05 UTC", body, StringComparison.Ordinal);
        Assert.DoesNotContain("sig=1", body, StringComparison.Ordinal);
        Assert.True(title.Length <= 300);
    }

    [Fact]
    public void Backoff_doubles_from_one_minute_and_caps()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), NotificationBackoff.After(1));
        Assert.Equal(TimeSpan.FromMinutes(2), NotificationBackoff.After(2));
        Assert.Equal(TimeSpan.FromMinutes(64), NotificationBackoff.After(7));
        Assert.Equal(NotificationBackoff.Cap, NotificationBackoff.After(30));
        Assert.Equal(TimeSpan.FromMinutes(10), NotificationBackoff.After(1, TimeSpan.FromMinutes(10)));
        Assert.Equal(NotificationBackoff.Cap, NotificationBackoff.After(1, TimeSpan.FromDays(3)));
        Assert.False(NotificationBackoff.Exhausted(7, 8));
        Assert.True(NotificationBackoff.Exhausted(8, 8));
    }

    [Fact]
    public void Subscriptions_match_exact_and_wildcards()
    {
        Assert.Equal(["incident.opened", "incident.*", "*"], NotificationEvents.MatchingSubscriptions(NotificationEvents.IncidentOpened));
        Assert.Equal(["other", "*"], NotificationEvents.MatchingSubscriptions("other"));
    }

    [Theory]
    [InlineData(null, IncidentSeverity.Warning, true)]
    [InlineData("{\"minSeverity\":\"Major\"}", IncidentSeverity.Warning, false)]
    [InlineData("{\"minSeverity\":\"major\"}", IncidentSeverity.Critical, true)]
    [InlineData("{\"kinds\":[\"disk_usage\"]}", IncidentSeverity.Warning, true)]
    [InlineData("{\"kinds\":[\"dead_jobs\"]}", IncidentSeverity.Critical, false)]
    [InlineData("{\"minSeverity\":\"bogus\"}", IncidentSeverity.Critical, false)]
    [InlineData("not json", IncidentSeverity.Critical, false)]
    public void Subscription_filters(string? filter, IncidentSeverity severity, bool expected) =>
        Assert.Equal(expected, IncidentStore.Matches(filter, IncidentKinds.DiskUsage, severity));
}

public sealed class MetricsAccessTests
{
    private static readonly IReadOnlyList<IPNetwork> Networks = MetricsAccess.ParseNetworks(["10.20.0.0/16", "nonsense", "fd00::/8"]);

    [Fact]
    public void Only_valid_networks_are_parsed() => Assert.Equal(2, Networks.Count);

    [Theory]
    [InlineData("127.0.0.1", false, true)]
    [InlineData("::1", false, true)]
    [InlineData("::ffff:127.0.0.1", false, true)]
    [InlineData("10.20.3.4", false, true)]
    [InlineData("fd12::5", false, true)]
    [InlineData("10.21.0.1", false, false)]
    [InlineData("203.0.113.9", false, false)]
    [InlineData("127.0.0.1", true, false)] // came through a proxy
    public void Scrape_access(string ip, bool proxied, bool expected) =>
        Assert.Equal(expected, MetricsAccess.IsAllowed(IPAddress.Parse(ip), proxied, Networks));

    [Fact]
    public void Unknown_remote_address_is_refused() => Assert.False(MetricsAccess.IsAllowed(null, false, Networks));
}
