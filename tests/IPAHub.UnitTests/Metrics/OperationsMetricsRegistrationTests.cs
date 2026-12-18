using System.Diagnostics.Metrics;
using IPAHub.Infrastructure.Operations;
using Microsoft.Extensions.DependencyInjection;

namespace IPAHub.UnitTests.Metrics;

/// <summary>The container builds <see cref="OperationsMetrics"/> the way the operations module registers it (no
/// <see cref="DbPoolMetrics"/> registration): the optional pool parameter falls back to the shared listener.</summary>
public sealed class OperationsMetricsRegistrationTests
{
    [Fact]
    public void Container_resolves_operations_metrics_and_publishes_the_pool_gauges()
    {
        using var services = new ServiceCollection().AddMetrics().AddSingleton<OperationsMetrics>()
            .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
        var factory = services.GetRequiredService<IMeterFactory>();
        var names = new List<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (i, _) =>
        {
            if (ReferenceEquals(i.Meter.Scope, factory)) names.Add(i.Name);
        };
        listener.Start();

        var metrics = services.GetRequiredService<OperationsMetrics>();

        Assert.NotNull(metrics.SourceFetchBytes);
        Assert.Contains("ipahub.db.pool.connections", names);
        Assert.Contains("ipahub.db.pool.max", names);
        Assert.Contains("ipahub.db.pool.pending_requests", names);
        Assert.Contains("ipahub.db.pool.timeouts", names);
        Assert.Contains("ipahub.publication.size", names);
        Assert.Contains("ipahub.publication.files", names);
        Assert.Contains("ipahub.backup.age", names);
        Assert.Contains("ipahub.source.fetch.bytes", names);
    }
}
