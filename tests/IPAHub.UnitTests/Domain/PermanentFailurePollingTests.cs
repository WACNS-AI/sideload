using IPAHub.Domain;

namespace IPAHub.UnitTests.Domain;

/// <summary>Permanent failures (401/403/404/410/451, blocked destination) skip the transient backoff (spec §6: do not
/// retry permanent failures indiscriminately).</summary>
public class PermanentFailurePollingTests
{
    [Theory]
    [InlineData(ActivityTier.ExtremelyActive, 1)]
    [InlineData(ActivityTier.Normal, 1)]
    [InlineData(ActivityTier.Dormant, 1)]
    [InlineData(ActivityTier.ExtremelyActive, 30)]
    public void Permanent_failure_waits_about_a_day_from_the_first_failure_on(ActivityTier tier, int failures)
    {
        Assert.Equal(PollingPolicy.PermanentFailureDelay, PollingPolicy.NextDelay(tier, failures, null, 0.5, permanentFailure: true));
        var lo = PollingPolicy.NextDelay(tier, failures, null, 0, permanentFailure: true);
        var hi = PollingPolicy.NextDelay(tier, failures, null, 1, permanentFailure: true);
        Assert.InRange(lo, TimeSpan.FromMinutes(1296) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1296) + TimeSpan.FromSeconds(1)); // 21.6 h
        Assert.InRange(hi, TimeSpan.FromMinutes(1584) - TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1584) + TimeSpan.FromSeconds(1)); // 26.4 h
    }

    [Fact]
    public void First_permanent_failure_is_much_longer_than_the_first_transient_one()
    {
        var transient = PollingPolicy.NextDelay(ActivityTier.Active, 1, null, 0.5);
        var permanent = PollingPolicy.NextDelay(ActivityTier.Active, 1, null, 0.5, permanentFailure: true);
        Assert.True(permanent >= transient * 10, $"{permanent} vs {transient}");
    }

    [Fact]
    public void Short_retry_after_does_not_shorten_a_permanent_failure()
    {
        Assert.Equal(PollingPolicy.PermanentFailureDelay,
            PollingPolicy.NextDelay(ActivityTier.Active, 1, TimeSpan.FromMinutes(1), 0.5, permanentFailure: true));
    }

    [Fact]
    public void Longer_admin_minimum_still_wins()
    {
        var weekly = TimeSpan.FromDays(7);
        Assert.Equal(weekly, PollingPolicy.NextDelay(ActivityTier.Active, 1, null, 0.5, weekly, permanentFailure: true));
    }
}
