using IPAHub.Contracts.Admin;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>How Telegram channels are read and how much of them is kept (ADR 0016). Read at every sync, so a change applies
/// without a restart.</summary>
public sealed class TelegramOptions
{
    public const string Section = "Telegram";

    /// <summary>Where files are kept (<see cref="TelegramStorageModes"/>), unless a channel has its own choice.</summary>
    public string Storage { get; set; } = TelegramStorageModes.Telegram;
    /// <summary>Minutes between two looks at the same channel.</summary>
    public int ScanMinutes { get; set; } = 15;
    /// <summary>Highest versions of an app that are kept, whatever was posted last; older copies are deleted.</summary>
    public int KeepVersions { get; set; } = 3;
    /// <summary>Seconds between two copied files, so that the account does not look like a machine that empties channels. 0: none.</summary>
    public int CopyPauseSeconds { get; set; } = 3;
    public int MaxFileMegabytes { get; set; } = 2048;
    /// <summary>Downloads streamed at the same time, for all visitors together.</summary>
    public int MaxDownloads { get; set; } = 8;
    /// <summary>Most gigabytes kept in Cloudflare, which costs money above its free amount.</summary>
    public int MaxCloudGigabytes { get; set; } = 100;
}
