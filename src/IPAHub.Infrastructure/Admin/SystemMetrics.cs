using System.Diagnostics;
using System.Globalization;
using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Admin;

/// <summary>Measured host resources for the admin overview. Every value is null when it cannot be measured (spec §13:
/// never fake statistics).</summary>
public sealed record SystemSample(double? CpuPercent, long? MemoryUsedBytes, long? MemoryLimitBytes, long? DiskFreeBytes, long? DiskTotalBytes);

/// <summary>Where the Linux metric files live. Overridable so tests can point at fixture directories.</summary>
public sealed class SystemMetricsOptions
{
    public string ProcStatPath { get; set; } = "/proc/stat";
    public string CgroupRoot { get; set; } = "/sys/fs/cgroup";
    /// <summary>Delay between the two /proc/stat samples when no recent sample exists.</summary>
    public int CpuSampleMilliseconds { get; set; } = 250;
}

/// <summary>
/// CPU from /proc/stat (delta of two samples), memory from cgroup v2 (memory.current without the file cache that can be
/// freed, as "docker stats" counts it, and memory.max) when present,
/// otherwise the process working set and the GC's view of available memory; disk from <see cref="DriveInfo"/> of the
/// storage root. Singleton: keeps the previous CPU sample so repeated calls measure the interval between them.
/// </summary>
public sealed class SystemMetrics(IOptions<StorageOptions> storage, IOptions<SystemMetricsOptions> options, TimeProvider clock)
{
    private readonly Lock _lock = new();
    private (CpuTimes Times, DateTimeOffset At)? _last;

    public readonly record struct CpuTimes(ulong Idle, ulong Total);

    public async Task<SystemSample> SampleAsync(CancellationToken ct)
    {
        var cpu = await CpuPercentAsync(ct);
        var (used, limit) = Memory();
        var (free, total) = Disk();
        return new SystemSample(cpu, used, limit, free, total);
    }

    private async Task<double?> CpuPercentAsync(CancellationToken ct)
    {
        var o = options.Value;
        var first = ReadCpu(o.ProcStatPath);
        if (first is null) return null;
        var now = clock.GetUtcNow();

        (CpuTimes Times, DateTimeOffset At)? previous;
        lock (_lock) previous = _last;

        CpuTimes before, after;
        if (previous is { } p && now - p.At < TimeSpan.FromMinutes(1) && now - p.At > TimeSpan.FromMilliseconds(100)
            && first.Value.Total > p.Times.Total)
        {
            before = p.Times;
            after = first.Value;
        }
        else
        {
            await Task.Delay(Math.Clamp(o.CpuSampleMilliseconds, 10, 2000), ct);
            var second = ReadCpu(o.ProcStatPath);
            if (second is null) return null;
            before = first.Value;
            after = second.Value;
            now = clock.GetUtcNow();
        }

        lock (_lock) _last = (after, now);
        return CpuPercent(before, after);
    }

    private static CpuTimes? ReadCpu(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var reader = new StreamReader(path);
            return ParseProcStat(reader.ReadLine());
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>Parses the aggregate "cpu" line of /proc/stat. Idle includes iowait; guest time is already counted in user.</summary>
    public static CpuTimes? ParseProcStat(string? cpuLine)
    {
        if (cpuLine is null) return null;
        var parts = cpuLine.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 5 || parts[0] != "cpu") return null;
        var values = new List<ulong>();
        // user nice system idle iowait irq softirq steal [guest guest_nice]
        foreach (var p in parts.Skip(1).Take(8))
        {
            if (!ulong.TryParse(p, NumberStyles.None, CultureInfo.InvariantCulture, out var v)) return null;
            values.Add(v);
        }

        ulong total = 0;
        foreach (var v in values) total += v;
        var idle = values[3] + (values.Count > 4 ? values[4] : 0);
        return new CpuTimes(idle, total);
    }

    /// <summary>Busy share between two samples, 0..100, or null when no time elapsed.</summary>
    public static double? CpuPercent(CpuTimes before, CpuTimes after)
    {
        if (after.Total <= before.Total || after.Idle < before.Idle) return null;
        var total = after.Total - before.Total;
        var idle = after.Idle - before.Idle;
        if (idle > total) return null;
        return Math.Round((total - idle) * 100.0 / total, 1);
    }

    private (long? Used, long? Limit) Memory()
    {
        var root = options.Value.CgroupRoot;
        var current = TryRead(Path.Combine(root, "memory.current"));
        if (current is not null)
        {
            var (used, limit) = ParseCgroupMemory(current, TryRead(Path.Combine(root, "memory.max")), TryRead(Path.Combine(root, "memory.stat")));
            if (used is not null)
                return (used, limit ?? GcLimit());
        }

        try
        {
            using var self = Process.GetCurrentProcess();
            return (self.WorkingSet64, GcLimit());
        }
        catch (InvalidOperationException)
        {
            return (null, GcLimit());
        }
    }

    /// <summary>cgroup v2: memory.current is bytes used; memory.max is bytes or "max" (no limit → null). memory.current
    /// also counts the cache of files read and written, which the kernel frees when memory is needed. Every publication
    /// writes hundreds of megabytes of files, so without taking off <c>inactive_file</c> of memory.stat the figure stands
    /// near the limit whatever the app needs.</summary>
    public static (long? Used, long? Limit) ParseCgroupMemory(string? current, string? max, string? stat = null)
    {
        long? used = long.TryParse(current?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var u) ? u : null;
        long? limit = long.TryParse(max?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m > 0 ? m : null;
        const string cacheKey = "inactive_file ";
        var cache = stat?.Split('\n').FirstOrDefault(l => l.StartsWith(cacheKey, StringComparison.Ordinal));
        if (used is { } all && cache is not null && long.TryParse(cache[cacheKey.Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var freeable)
            && freeable <= all)
            used = all - freeable;
        return (used, limit);
    }

    private static long? GcLimit()
    {
        var available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
        return available > 0 ? available : null;
    }

    private (long? Free, long? Total) Disk()
    {
        try
        {
            var root = Path.GetFullPath(storage.Value.Root);
            var probe = root;
            while (!Directory.Exists(probe))
            {
                var parent = Path.GetDirectoryName(probe);
                if (parent is null || parent == probe) return (null, null);
                probe = parent;
            }

            var drive = new DriveInfo(probe);
            return drive.IsReady ? (drive.AvailableFreeSpace, drive.TotalSize) : (null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, null);
        }
    }

    private static string? TryRead(string path)
    {
        try
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }
}
