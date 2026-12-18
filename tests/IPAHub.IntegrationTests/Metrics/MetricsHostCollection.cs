namespace IPAHub.IntegrationTests.Metrics;

/// <summary>
/// The host's meter provider selects the "IPAHub" meter by name, so it sees every live <c>OperationsMetrics</c> in the
/// process, including other test classes' with their own snapshots. Two observable gauges with the same name feed one
/// stream whose last reported value wins, so exact-value scrapes of the host run alone: a collection that never runs in
/// parallel with other test classes.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class MetricsHostCollection
{
    public const string Name = "Metrics host scrape (serial)";
}
