using IPAHub.Infrastructure.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Operations;

public sealed record DiskUsageSample(long TotalBytes, long FreeBytes)
{
    public double UsedPercent => TotalBytes <= 0 ? 0 : Math.Round(100.0 * (TotalBytes - FreeBytes) / TotalBytes, 1);
}

/// <summary>Disk usage of the filesystem holding Storage:Root. Returns null when it cannot be measured (unknown is not
/// "fine" and not "full": callers neither pause nor alert on it).</summary>
public interface IDiskUsageProbe
{
    DiskUsageSample? Sample();
}

public enum DiskLevel
{
    Normal,
    Warning,
    Major,
    Critical,
}

/// <summary>High-water marks (spec §3): 75 % warning, 85 % major, 95 % critical. From 85 % nonessential background work
/// (discovery, download checks) pauses so ingestion and publication keep the remaining space.</summary>
public static class DiskPressure
{
    public const double WarningPercent = 75, MajorPercent = 85, CriticalPercent = 95;

    public static DiskLevel LevelOf(double usedPercent) => usedPercent switch
    {
        >= CriticalPercent => DiskLevel.Critical,
        >= MajorPercent => DiskLevel.Major,
        >= WarningPercent => DiskLevel.Warning,
        _ => DiskLevel.Normal,
    };

    public static bool PausesNonessentialWork(DiskLevel level) => level >= DiskLevel.Major;

    public static bool PausesNonessentialWork(DiskUsageSample? sample) =>
        sample is not null && PausesNonessentialWork(LevelOf(sample.UsedPercent));
}

public sealed class DriveDiskUsageProbe(IOptions<StorageOptions> storage, ILogger<DriveDiskUsageProbe> log) : IDiskUsageProbe
{
    public DiskUsageSample? Sample()
    {
        try
        {
            var root = Path.GetFullPath(storage.Value.Root);
            Directory.CreateDirectory(root);
            // On Windows a DriveInfo needs the drive root; on Unix any path inside the filesystem works (statvfs).
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(root)! : root);
            return drive.TotalSize > 0 ? new DiskUsageSample(drive.TotalSize, drive.AvailableFreeSpace) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            log.LogWarning(ex, "Disk usage of the storage root could not be measured");
            return null;
        }
    }
}
