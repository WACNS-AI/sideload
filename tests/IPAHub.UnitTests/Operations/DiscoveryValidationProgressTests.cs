using IPAHub.Infrastructure.Operations;

namespace IPAHub.UnitTests.Operations;

/// <summary>Validation progress is kept in the candidate's evidence so deferrals and unexpected errors never use up a
/// validation attempt, whatever the job's own attempt counter says.</summary>
public sealed class DiscoveryValidationProgressTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Progress_round_trips_through_retry_evidence()
    {
        var evidence = DiscoveryService.Evidence(T0, ("reason", DiscoveryService.RetryPendingReason), ("errorCode", "local_queue_timeout"),
            ("attempts", 2), ("deferrals", 5), ("errors", 1));
        Assert.Equal(new DiscoveryService.ValidationProgress(2, 5, 1), DiscoveryService.ValidationProgress.Parse(evidence));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{ not json")]
    [InlineData("[1,2]")]
    [InlineData("{\"reason\":\"valid\",\"attempts\":3}")]
    [InlineData("{\"reason\":\"unreachable\",\"attempts\":3}")]
    [InlineData("{\"attempts\":3}")]
    public void Anything_but_retry_evidence_starts_from_zero(string? evidence) =>
        Assert.Equal(default, DiscoveryService.ValidationProgress.Parse(evidence));

    [Fact]
    public void Malformed_counters_read_as_zero()
    {
        var p = DiscoveryService.ValidationProgress.Parse("{\"reason\":\"retry_pending\",\"attempts\":\"x\",\"deferrals\":-4,\"errors\":1.5}");
        Assert.Equal(new DiscoveryService.ValidationProgress(0, 0, 0), p);
    }
}
