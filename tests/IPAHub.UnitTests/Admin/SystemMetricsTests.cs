using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;

namespace IPAHub.UnitTests.Admin;

public sealed class SystemMetricsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "ipahub-metrics-" + Guid.NewGuid().ToString("N")[..8]);

    public SystemMetricsTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Proc_stat_cpu_line_is_parsed_with_iowait_as_idle()
    {
        var t = SystemMetrics.ParseProcStat("cpu  100 0 50 800 50 0 0 0 0 0");
        Assert.NotNull(t);
        Assert.Equal(850UL, t.Value.Idle);
        Assert.Equal(1000UL, t.Value.Total);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cpu0 1 2 3 4")]
    [InlineData("intr 1 2 3 4 5")]
    [InlineData("cpu  a b c d e")]
    public void Malformed_proc_stat_gives_null(string? line) => Assert.Null(SystemMetrics.ParseProcStat(line));

    [Fact]
    public void Cpu_percent_is_the_busy_share_between_two_samples()
    {
        var before = new SystemMetrics.CpuTimes(800, 1000);
        var after = new SystemMetrics.CpuTimes(1100, 1400); // 400 ticks, 300 idle → 25 % busy
        Assert.Equal(25.0, SystemMetrics.CpuPercent(before, after));
        Assert.Null(SystemMetrics.CpuPercent(before, before)); // no time elapsed: unknown, not 0
    }

    [Theory]
    [InlineData("1048576\n", "2097152\n", 1048576L, 2097152L)]
    [InlineData("1048576\n", "max\n", 1048576L, null)]
    [InlineData("garbage", "max", null, null)]
    public void Cgroup_v2_memory_files_are_parsed(string current, string max, long? used, long? limit)
    {
        var (u, l) = SystemMetrics.ParseCgroupMemory(current, max);
        Assert.Equal(used, u);
        Assert.Equal(limit, l);
    }

    [Theory]
    [InlineData("anon 700\ninactive_file 300\nactive_file 50\n", 700L)]
    [InlineData("anon 700\nactive_file 50\n", 1000L)] // the kernel does not say: nothing is taken off
    [InlineData("inactive_file many\n", 1000L)]
    [InlineData("inactive_file 5000\n", 1000L)] // read at another moment, larger than the total
    [InlineData(null, 1000L)]
    public void File_cache_that_can_be_freed_is_not_counted_as_used(string? stat, long used) =>
        Assert.Equal((used, 2000L), SystemMetrics.ParseCgroupMemory("1000\n", "2000\n", stat));

    private SystemMetrics Create(string procStat, string cgroup, FakeTimeProvider? clock = null) => new(
        Options.Create(new StorageOptions { Root = _dir }),
        Options.Create(new SystemMetricsOptions { ProcStatPath = procStat, CgroupRoot = cgroup, CpuSampleMilliseconds = 10 }),
        clock ?? new FakeTimeProvider(DateTimeOffset.UtcNow));

    [Fact]
    public async Task Reads_cgroup_memory_and_disk_and_leaves_missing_cpu_null()
    {
        var cg = Path.Combine(_dir, "cgroup");
        Directory.CreateDirectory(cg);
        await File.WriteAllTextAsync(Path.Combine(cg, "memory.current"), "52428800\n");
        await File.WriteAllTextAsync(Path.Combine(cg, "memory.stat"), "anon 1\ninactive_file 2428800\n");
        await File.WriteAllTextAsync(Path.Combine(cg, "memory.max"), "1073741824\n");

        var sample = await Create(Path.Combine(_dir, "no-such-proc-stat"), cg).SampleAsync(CancellationToken.None);

        Assert.Null(sample.CpuPercent); // not measurable here: never invented
        Assert.Equal(50000000L, sample.MemoryUsedBytes);
        Assert.Equal(1073741824L, sample.MemoryLimitBytes);
        Assert.NotNull(sample.DiskTotalBytes);
        Assert.True(sample.DiskFreeBytes <= sample.DiskTotalBytes);
    }

    [Fact]
    public async Task Without_cgroup_falls_back_to_process_memory()
    {
        var sample = await Create(Path.Combine(_dir, "none"), Path.Combine(_dir, "no-cgroup")).SampleAsync(CancellationToken.None);
        Assert.True(sample.MemoryUsedBytes > 0);
    }

    [Fact]
    public async Task Cpu_is_measured_from_proc_stat_samples()
    {
        var stat = Path.Combine(_dir, "stat");
        await File.WriteAllTextAsync(stat, "cpu  100 0 100 800 0 0 0 0 0 0\ncpu0 1 1 1 1\n");
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var metrics = Create(stat, Path.Combine(_dir, "no-cgroup"), clock);
        // Same counters twice: no elapsed ticks, so the value is unknown rather than a made-up 0 %.
        Assert.Null((await metrics.SampleAsync(CancellationToken.None)).CpuPercent);

        // A later call measures against the previous sample: +400 ticks of which 100 idle → 75 % busy.
        await File.WriteAllTextAsync(stat, "cpu  250 0 250 900 0 0 0 0 0 0\n");
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(75.0, (await metrics.SampleAsync(CancellationToken.None)).CpuPercent);
    }
}
