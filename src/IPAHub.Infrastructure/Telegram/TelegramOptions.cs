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
    /// <summary>Newest files of a channel waiting for approval whose details are read and looked up again; 0: all.</summary>
    public int FilesBeforeApproval { get; set; } = 200;
    /// <summary>How long to pause between posts, files read and files copied (<see cref="TelegramPaces"/>).</summary>
    public string Pace { get; set; } = TelegramPaces.Smart;
    /// <summary>The pause the pace Smart begins with, in seconds, until it has learned another.</summary>
    public int SmartStartSeconds { get; set; } = 3;
    /// <summary>The smallest pause the pace Smart goes down to, in seconds.</summary>
    public int SmartMinSeconds { get; set; } = 1;
    /// <summary>The longest pause of the pace Smart, in seconds.</summary>
    public int SmartMaxSeconds { get; set; } = 120;
    /// <summary>Steps without a wait before Smart gets faster.</summary>
    public int SmartCalmSteps { get; set; } = 20;
    /// <summary>How much shorter the pause gets then, in percent.</summary>
    public int SmartFasterPercent { get; set; } = 25;
    /// <summary>How much longer the pause gets when Telegram asks to wait, in percent.</summary>
    public int SmartSlowerPercent { get; set; } = 100;
    /// <summary>Smart stays above the pause at which Telegram asked to wait, also after a restart.</summary>
    public bool SmartRemember { get; set; } = true;
    /// <summary>How far above that pause it stays, in percent.</summary>
    public int SmartMarginPercent { get; set; } = 25;
    /// <summary>Days after which it may try a shorter pause again; 0: never.</summary>
    public int SmartForgetDays { get; set; } = 7;
    /// <summary>The pause with the pace Fixed, in seconds.</summary>
    public int PauseSeconds { get; set; } = 3;
    /// <summary>Most reading steps in a day (UTC), each 100 posts or the details of one file; 0: no limit.</summary>
    public int MaxReadsPerDay { get; set; } = 5000;
    /// <summary>Most files copied in a day (UTC); 0: no limit.</summary>
    public int MaxCopiesPerDay { get; set; } = 300;
    /// <summary>This many waits within <see cref="RestWindowMinutes"/> lead to a rest of <see cref="RestHours"/>; 0: never.</summary>
    public int RestAfterWaits { get; set; } = 3;
    public int RestWindowMinutes { get; set; } = 30;
    public int RestHours { get; set; } = 6;
    /// <summary>A rest opens an incident, which notifies the owner.</summary>
    public bool AlertOnRest { get; set; } = true;
    public int MaxFileMegabytes { get; set; } = 2048;
    /// <summary>Downloads streamed at the same time, for all visitors together.</summary>
    public int MaxDownloads { get; set; } = 8;
    /// <summary>Most gigabytes kept in Cloudflare, which costs money above its free amount.</summary>
    public int MaxCloudGigabytes { get; set; } = 100;
}
