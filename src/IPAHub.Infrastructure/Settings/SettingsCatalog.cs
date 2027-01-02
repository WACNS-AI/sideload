using System.Text.RegularExpressions;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Publication;
using IPAHub.Application.Publication.Custom;
using IPAHub.Contracts.Admin;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Http;
using IPAHub.Infrastructure.Http.Proxies;
using IPAHub.Infrastructure.Operations;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.ReadModels;
using IPAHub.Infrastructure.Storage;
using IPAHub.Infrastructure.Telegram;
using static IPAHub.Infrastructure.Settings.SettingDefinitions;

namespace IPAHub.Infrastructure.Settings;

/// <summary>
/// The settings of the application and infrastructure layers the owner may change from the admin UI (settings the
/// inventory places in the database). Connection strings, secrets, paths, network trust and anything needed before
/// the database is reachable stay in configuration and are not listed. Internal SystemSettings rows (the rollback pin
/// <c>Publication:PinnedGeneration</c>, shrink acceptances <c>Ingestion:AcceptShrink:*</c>) are not settings.
/// Every consumer reads these through <c>IOptions&lt;T&gt;</c> (computed once per process), so they apply after a
/// restart, except the two download-check settings that are read from SystemSettings on every scheduling pass and the
/// proxy and Telegram settings, which are read through <c>IOptionsMonitor</c> on every use.
/// </summary>
public static partial class SettingsCatalog
{
    public const string Limits = "Limits";
    public const string Polling = "Polling";
    public const string Health = "Health and alerts";
    public const string Publishing = "Publication";
    public const string Discovery = "Discovery";
    public const string DownloadChecks = "Download checks";
    public const string Retention = "Retention";
    public const string Notifications = "Notifications";
    public const string Network = "Network";
    public const string Proxies = "Proxies";
    public const string Caching = "Caching";
    public const string Telegram = "Telegram";

    private const long MiB = 1024 * 1024;

    public static IReadOnlyList<SettingDefinition> Definitions { get; } = Build();

    /// <summary>Cross-setting rules checked on save.</summary>
    public static IReadOnlyList<SettingRelation> Relations { get; } =
    [
        new("Ingestion:MaxResponseBytes", "Ingestion:MaxDecompressedBytes", Strict: false),
        new("Ingestion:DegradedAfterFailures", "Ingestion:OfflineAfterFailures", Strict: true),
        new("Proxies:RestMinutes", "Proxies:MaxRestMinutes", Strict: false),
        new("Publication:CoalesceSeconds", "Publication:MaxDelaySeconds", Strict: false),
    ];

    private static List<SettingDefinition> Build()
    {
        const string ing = IngestionOptions.Section;
        const string pub = PublicationOptions.Section;
        const string custom = CustomRepoOptions.Section;
        const string disc = DiscoveryOptions.Section;
        const string dl = DownloadCheckOptions.Section;
        const string ret = RetentionOptions.Section;
        const string health = HealthOptions.Section;
        const string note = NotificationOptions.Section;
        const string cat = CatalogOptions.Section;
        const string fetch = FetcherOptions.Section;
        const string proxy = ProxyOptions.Section;
        const string rm = ReadModelOptions.Section;
        const string tg = TelegramOptions.Section;

        return
        [
            // Ingestion limits: hard bounds protect the process (768 MiB container) from oversized or hostile feeds.
            Long<IngestionOptions>(ing, o => o.MaxResponseBytes, Limits, "Largest download per fetch (bytes)",
                "Largest compressed response, in bytes, that a source fetch or discovery check downloads before giving up. Must not exceed the largest decompressed size.",
                1 * MiB, 100 * MiB),
            Long<IngestionOptions>(ing, o => o.MaxDecompressedBytes, Limits, "Largest decompressed document (bytes)",
                "Largest size, in bytes, a response may reach after gzip or brotli decompression before the fetch is rejected. Protects memory against decompression bombs.",
                1 * MiB, 256 * MiB),
            Int<IngestionOptions>(ing, o => o.MaxJsonDepth, Limits, "Deepest JSON nesting",
                "Deepest JSON nesting accepted when a source document is parsed. Too low rejects valid repositories; too high risks running out of stack.",
                16, 128),
            Int<IngestionOptions>(ing, o => o.MaxEntriesPerSource, Limits, "Most apps per source",
                "Most app entries read from one source document; further entries are ignored.", 100, 100_000),
            Seconds<IngestionOptions>(ing, o => o.FetchDeadlineSeconds, Polling, "Fetch time limit",
                "Seconds allowed for one source fetch (connect, download and decompress) before it fails.", 5, 300),
            // The shrink rules are owner-only: loosening them would accept a shrink, which no API key may do.
            Double<IngestionOptions>(ing, o => o.MinRetainedShare, Health, "Suspicious shrink threshold",
                "When a new fetch keeps less than this share of a source's previous app count (0 to 1), the drop is treated as suspicious and the last good data is kept. 0 turns the check off. Only applies to sources that had at least 20 apps.",
                0, 1) with { OwnerOnly = true },
            Int<IngestionOptions>(ing, o => o.ShrinkAutoAcceptObservations, Health, "Auto-accept a shrink after (fetches)",
                "Identical fetches of the same shrunken document after which the drop is accepted automatically. 0 turns automatic acceptance off.",
                0, 50) with { OwnerOnly = true },
            Int<IngestionOptions>(ing, o => o.ShrinkAutoAcceptHours, Health, "Auto-accept a shrink after (hours)",
                "Hours the same shrunken document must have been seen before it is accepted automatically.", 0, 720) with { OwnerOnly = true },
            Int<IngestionOptions>(ing, o => o.DegradedAfterFailures, Health, "Degraded after failures",
                "Failed fetches in a row after which an active source is marked Degraded. Must be less than the Offline threshold.", 1, 50),
            Int<IngestionOptions>(ing, o => o.OfflineAfterFailures, Health, "Offline after failures",
                "Failed fetches in a row after which a source is marked Offline (also for sources still being validated).", 2, 200),

            // Publication
            Text<PublicationOptions>(pub, o => o.RepositoryName, Publishing, "Repository name",
                "Name written into every published repository file. Custom repositories add \" (custom)\".", 100, required: true),
            Text<PublicationOptions>(pub, o => o.RepositoryIdentifier, Publishing, "Repository identifier",
                "Base identifier of repo.json; other editions add a suffix. Changing it makes installers treat the repository as a new source.",
                100, required: true, IdentifierCheck),
            Text<PublicationOptions>(pub, o => o.Description, Publishing, "Repository description",
                "Description written into the published files (AltStore subtitle and description, ESign message). May be empty.", 1000,
                required: false),
            Text<PublicationOptions>(pub, o => o.IconUrl, Publishing, "Repository icon URL",
                "Icon of the repository itself, also the fallback icon of AltStore listings without one. Empty (the Sideload logo; a private feed shows its first listing's icon) or an https URL.", 2000,
                required: false, HttpsUrlCheck),
            Text<PublicationOptions>(pub, o => o.Website, Publishing, "Repository website",
                "Website link written into the AltStore-format files. Empty or an https URL.", 2000, required: false, HttpsUrlCheck),
            Int<PublicationOptions>(pub, o => o.KeepGenerations, Publishing, "Generations kept for rollback",
                "Published generations kept on disk so you can roll back; older ones are deleted after each publication.", 2, 100),
            Seconds<PublicationOptions>(pub, o => o.CoalesceSeconds, Publishing, "Quiet time before publishing",
                "Seconds the catalog must stay unchanged after a change before a publication is queued, so bursts of changes are published together. Must not exceed the longest wait.",
                0, 3600),
            Seconds<PublicationOptions>(pub, o => o.MaxDelaySeconds, Publishing, "Longest wait before publishing",
                "Seconds a changed catalog waits at most before it is published, even while changes keep arriving.", 1, 86_400),
            new SettingDefinition
            {
                Key = VersionedGenerationPolicy.GraceSecondsSetting,
                Group = Publishing,
                Label = "Previous generation grace period",
                Description = "Seconds the previous published generation stays downloadable after a new one goes live, so clients in the middle of a download can finish.",
                Type = SettingType.DurationSeconds,
                DefaultValue = VersionedGenerationPolicy.DefaultGraceSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Min = "1",
                Max = "86400",
            },
            Int<CatalogOptions>(cat, o => o.MaxVersionsPerListing, Publishing, "Versions per listing",
                "Versions of each app listing written into the published files.", 1, 1000),
            Int<CatalogOptions>(cat, o => o.AbsentGraceDays, Publishing, "Days a removed listing stays",
                "Days a listing stays published after its source stopped listing it; retention also uses it as the cut-off.", 0, 365),
            Seconds<CustomRepoOptions>(custom, o => o.CacheSeconds, Publishing, "Custom repository cache time",
                "Seconds one built custom repository is reused within a publication; also sent to clients as max-age.", 1, 86_400),
            Long<CustomRepoOptions>(custom, o => o.CacheSizeLimitBytes, Limits, "Custom repository cache size (bytes)",
                "Memory, in bytes, the custom-repository cache may use. Keep it well below the container memory limit.", 1 * MiB, 256 * MiB),
            Int<CustomRepoOptions>(custom, o => o.MaxConcurrentBuilds, Limits, "Custom repository builds at once",
                "Custom repositories built at the same time when the cache has no copy.", 1, 16),

            // Discovery
            List<DiscoveryOptions>(disc, o => o.AutoApproveHosts, Discovery, "Auto-approved hosts",
                "Host names, separated by commas, whose validated discovered sources are added without review. Their rights stay Unknown.",
                4000, HostCheck),
            Int<DiscoveryOptions>(disc, o => o.MaxCandidatesPerRun, Discovery, "New candidates per run",
                "Most new source candidates recorded from one source per discovery run. 0 records none.", 0, 10_000),
            Int<DiscoveryOptions>(disc, o => o.IntervalHours, Discovery, "Discovery interval (hours)",
                "Every active source is re-read for links to other sources once per this many hours.", 1, 168),
            Int<DiscoveryOptions>(disc, o => o.ValidationAttempts, Discovery, "Validation attempts",
                "Temporary validation failures a discovery candidate may have before it is rejected.", 1, 20),

            // Download checks: Enabled and MaxPerHour are read from SystemSettings on every scheduling pass.
            Bool<DownloadCheckOptions>(dl, o => o.Enabled, DownloadChecks, "Download checks on",
                "Turns the periodic availability checks of download links on or off.", live: true),
            Int<DownloadCheckOptions>(dl, o => o.MaxPerHour, DownloadChecks, "Checks per hour",
                "Most download-link checks per rolling hour across all workers. 0 stops checking.", 0, 10_000, live: true),
            Int<DownloadCheckOptions>(dl, o => o.BatchSize, DownloadChecks, "Links per batch",
                "Most download links put into one check batch.", 1, 200),
            Seconds<DownloadCheckOptions>(dl, o => o.ProbeDeadlineSeconds, DownloadChecks, "Time limit per link",
                "Seconds allowed for checking one download link.", 2, 120),
            Int<DownloadCheckOptions>(dl, o => o.ProbeConcurrency, DownloadChecks, "Links checked at once",
                "Download links checked at the same time within a batch (the fetcher's own limits still apply).", 1, 16),

            // Retention
            Int<RetentionOptions>(ret, o => o.FetchHistoryDays, Retention, "Fetch history (days)",
                "Days of source fetch history kept before older rows are deleted.", 1, 3650),
            Int<RetentionOptions>(ret, o => o.FetchHistoryKeepPerSource, Retention, "Fetch history kept per source",
                "Fetch history rows always kept for each source, whatever their age.", 0, 10_000),
            Int<RetentionOptions>(ret, o => o.JobExecutionDays, Retention, "Job runs (days)",
                "Days of job run records kept.", 1, 3650),
            Int<RetentionOptions>(ret, o => o.FinishedJobDays, Retention, "Finished jobs (days)",
                "Days that succeeded and cancelled jobs are kept.", 1, 3650),
            Int<RetentionOptions>(ret, o => o.DownloadCheckDays, Retention, "Download check results (days)",
                "Days of download-check results kept.", 1, 3650),
            Int<RetentionOptions>(ret, o => o.NotificationDays, Retention, "Sent notifications (days)",
                "Days that sent and failed notifications are kept.", 1, 3650),
            Int<RetentionOptions>(ret, o => o.BatchSize, Retention, "Rows deleted per step",
                "Rows deleted per statement while old data is cleaned up.", 1, 50_000),
            Int<StorageOptions>(StorageOptions.Section, o => o.SnapshotsPerSource, Retention, "Raw copies kept per source",
                "Raw downloaded copies of each source's feed kept on disk, newest first.", 1, 100),

            // Health and alerts
            Seconds<HealthOptions>(health, o => o.IntervalSeconds, Health, "Health check interval",
                "Seconds between health checks (incident checks, metrics, notification delivery).", 10, 3600),
            Int<HealthOptions>(health, o => o.SourceFailureThreshold, Health, "Source failures before an incident",
                "Failed fetches in a row of one source before a source incident opens.", 1, 1000),
            Double<HealthOptions>(health, o => o.PublicationStaleHours, Health, "Publication overdue after (hours)",
                "Hours the catalog may wait for a successful publication after a change before an incident opens.", 0.1, 720),
            Double<HealthOptions>(health, o => o.BackupMaxAgeHours, Health, "Backup overdue after (hours)",
                "Hours since the last successful backup before an incident opens.", 1, 720),
            Int<HealthOptions>(health, o => o.OpenAfterEvaluations, Health, "Checks before an incident opens",
                "Health checks in a row that must see a problem before its incident opens.", 1, 100),
            Int<HealthOptions>(health, o => o.ResolveAfterEvaluations, Health, "Checks before an incident resolves",
                "Clean health checks in a row before an open incident resolves.", 1, 100),
            Int<SystemMetricsOptions>("Admin:SystemMetrics", o => o.CpuSampleMilliseconds, Health, "CPU sample time (ms)",
                "Milliseconds between the two CPU readings taken when the admin overview measures CPU use.", 10, 2000),

            // Notifications
            Int<NotificationOptions>(note, o => o.MaxAttempts, Notifications, "Delivery attempts",
                "Attempts to deliver one notification before it is marked failed.", 1, 100),
            Int<NotificationOptions>(note, o => o.BatchSize, Notifications, "Notifications per run",
                "Notifications sent per delivery run.", 1, 500),
            Seconds<NotificationOptions>(note, o => o.TimeoutSeconds, Notifications, "Send time limit",
                "Seconds allowed for one Telegram or Discord message.", 2, 120),

            // Network (the upstream fetcher)
            Text<FetcherOptions>(fetch, o => o.UserAgent, Network, "User-Agent",
                "User-Agent header sent with every request to upstream sources.", 300, required: true, UserAgentCheck),
            Int<FetcherOptions>(fetch, o => o.MaxRedirects, Network, "Redirects followed",
                "Most HTTP redirects followed for one upstream request; every hop is checked again. 0 follows none.", 0, 10),
            Int<FetcherOptions>(fetch, o => o.GlobalConcurrency, Network, "Requests at once",
                "Most upstream requests in flight at the same time, across all hosts.", 1, 64),
            Int<FetcherOptions>(fetch, o => o.PerHostConcurrency, Network, "Requests at once per host",
                "Most requests in flight at the same time to any one upstream host.", 1, 16),
            Seconds<FetcherOptions>(fetch, o => o.QueueTimeoutSeconds, Network, "Wait for a free slot",
                "Seconds a request may wait for a free slot before it fails locally (the upstream is not contacted).", 1, 600),

            // Outbound proxies (the list itself is managed on the Proxies page)
            Text<ProxyOptions>(proxy, o => o.Hosts, Proxies, "Hosts that use proxies",
                "Comma-separated host names whose source fetches go through the stored proxies. Every other host is fetched directly. Empty turns the proxies off.",
                1000, required: false, HostListCheck, live: true),
            Bool<ProxyOptions>(proxy, o => o.UseDirect, Proxies, "Also use the direct connection",
                "Whether the server's own connection takes turns with the proxies. It is always used when no proxy is stored.", live: true),
            Int<ProxyOptions>(proxy, o => o.MaxAttempts, Proxies, "Connections tried per request",
                "Most connections tried for one request when a proxy fails or is rate limited.", 1, 10, live: true),
            Seconds<ProxyOptions>(proxy, o => o.AttemptSeconds, Proxies, "Time limit per proxied try",
                "Seconds one try through a proxy may take. All tries together also stay within the fetch deadline.", 3, 120, live: true),
            Int<ProxyOptions>(proxy, o => o.RestMinutes, Proxies, "First rest after a problem (minutes)",
                "Minutes a connection rests after a problem, doubling with each further problem in a row. A rate limit that names its end rests until then.", 1, 1440, live: true),
            Int<ProxyOptions>(proxy, o => o.MaxRestMinutes, Proxies, "Longest rest (minutes)",
                "Longest rest after repeated problems, in minutes.", 1, 1440, live: true),
            Text<ProxyOptions>(proxy, o => o.CheckUrl, Proxies, "Check address",
                "The https address a proxy check asks through each proxy. Any HTTP answer means the proxy works.", 300, required: true, HttpsUrlCheck, live: true),
            Seconds<ProxyOptions>(proxy, o => o.CheckSeconds, Proxies, "Check time limit",
                "Seconds a proxy check waits for an answer.", 3, 60, live: true),
            Int<ProxyOptions>(proxy, o => o.CheckParallel, Proxies, "Checks at once",
                "Proxy checks running at the same time.", 1, 50, live: true),
            Int<ProxyOptions>(proxy, o => o.MaxProxies, Proxies, "Most proxies in the list",
                "Most proxies stored. An import stops checking once the list is full.", 1, 1000, live: true),

            // Telegram (the account and the channels are managed on the Telegram page)
            Choice<TelegramOptions>(tg, o => o.Storage, Telegram, "Where files are kept",
                "Telegram: a private Telegram channel, streamed through this server. Cloudflare: the bucket set up on the Telegram page. Both: a copy in each, with Telegram as the reserve. A channel can have its own choice on the Telegram page. Download links stay the same.",
                TelegramStorageModes.All, live: true),
            Int<TelegramOptions>(tg, o => o.ScanMinutes, Telegram, "Time between looks at a channel (minutes)",
                "Minutes between two looks at the same Telegram channel.", 5, 1440, live: true),
            Int<TelegramOptions>(tg, o => o.KeepVersions, Telegram, "Versions kept per app",
                "Highest versions of each app whose uploaded files are kept, whatever was posted last. Older copies are deleted.", 1, 20, live: true),
            Int<TelegramOptions>(tg, o => o.FilesBeforeApproval, Telegram, "Files read before approval",
                "Newest files of a channel waiting for approval whose app details are read. The others are only listed, and read once you approve the channel. 0 reads all.", 0, 100_000, live: true),
            Choice<TelegramOptions>(tg, o => o.Pace, Telegram, "Reading and copying speed",
                "Smart: slows down when Telegram asks to wait and speeds up again. Fixed: always the pause below. Rapid: no pause, with more risk that Telegram limits the account. When Telegram asks to wait, Sideload always does.",
                TelegramPaces.All, live: true),
            Int<TelegramOptions>(tg, o => o.SmartStartSeconds, Telegram, "Smart: first pause (seconds)",
                "The pause between two steps until Smart has learned another.", 1, 120, live: true),
            Int<TelegramOptions>(tg, o => o.SmartMinSeconds, Telegram, "Smart: smallest pause (seconds)",
                "Smart does not go faster than this.", 1, 60, live: true),
            Int<TelegramOptions>(tg, o => o.SmartMaxSeconds, Telegram, "Smart: longest pause (seconds)",
                "Smart does not go slower than this.", 60, 600, live: true),
            Int<TelegramOptions>(tg, o => o.SmartCalmSteps, Telegram, "Smart: steps before going faster",
                "Steps in a row without a wait before the pause gets shorter.", 5, 1000, live: true),
            Int<TelegramOptions>(tg, o => o.SmartFasterPercent, Telegram, "Smart: how much faster (%)",
                "How much shorter the pause gets after those steps.", 5, 75, live: true),
            Int<TelegramOptions>(tg, o => o.SmartSlowerPercent, Telegram, "Smart: how much slower (%)",
                "How much longer the pause gets when Telegram asks to wait. 100 doubles it.", 10, 400, live: true),
            Bool<TelegramOptions>(tg, o => o.SmartRemember, Telegram, "Smart: remember the safe speed",
                "Smart stays slower than the speed at which Telegram asked to wait, also after a restart.", live: true),
            Int<TelegramOptions>(tg, o => o.SmartMarginPercent, Telegram, "Smart: distance from the unsafe speed (%)",
                "How much longer than the pause that led to a wait the pause stays.", 0, 200, live: true),
            Int<TelegramOptions>(tg, o => o.SmartForgetDays, Telegram, "Smart: try faster again after (days)",
                "Days without a wait after which Smart may go faster than the remembered safe speed. 0 is never.", 0, 365, live: true),
            Int<TelegramOptions>(tg, o => o.PauseSeconds, Telegram, "Fixed: pause (seconds)",
                "Used only when the speed is Fixed.", 1, 60, live: true),
            Int<TelegramOptions>(tg, o => o.MaxReadsPerDay, Telegram, "Most reading steps per day",
                "A step reads 100 posts or the details of one file. A big channel is then spread over several days. The last tenth is kept for new posts. The day starts at midnight UTC. 0 is no limit.", 0, 100000, live: true),
            Int<TelegramOptions>(tg, o => o.MaxCopiesPerDay, Telegram, "Most files copied per day",
                "Files copied to Telegram or Cloudflare. The day starts at midnight UTC. 0 is no limit.", 0, 10000, live: true),
            Int<TelegramOptions>(tg, o => o.RestAfterWaits, Telegram, "Rest after this many waits",
                "When Telegram asks to wait this often within the time below, Sideload stops reading and copying for some hours. Downloads go on. 0 turns this off.", 0, 100, live: true),
            Int<TelegramOptions>(tg, o => o.RestWindowMinutes, Telegram, "Rest: time in which waits count (minutes)",
                "Waits further apart than this do not lead to a rest.", 5, 1440, live: true),
            Int<TelegramOptions>(tg, o => o.RestHours, Telegram, "Rest: length (hours)",
                "How long Sideload rests. An owner can end it early on the Telegram page.", 1, 168, live: true),
            Bool<TelegramOptions>(tg, o => o.AlertOnRest, Telegram, "Rest: alert me",
                "A rest opens an incident, which is sent to the notification channels.", live: true),
            Int<TelegramOptions>(tg, o => o.MaxFileMegabytes, Telegram, "Largest file (MB)",
                "Larger files are not copied.", 10, 4096, live: true),
            Int<TelegramOptions>(tg, o => o.MaxDownloads, Telegram, "Downloads at once",
                "Most files streamed from Telegram to visitors at the same time. One visitor gets at most half of them. Every download uses this server's traffic.", 1, 100, live: true),
            Int<TelegramOptions>(tg, o => o.MaxCloudGigabytes, Telegram, "Most space in Cloudflare (GB)",
                "No more files are copied to Cloudflare once they reach this size. Cloudflare charges for space above its free amount.", 1, 10000, live: true),

            // Read models (public API caching)
            Seconds<ReadModelOptions>(rm, o => o.CacheSeconds, Caching, "Catalog answer cache time",
                "Seconds whole-catalog answers (statistics, category and tag counts, the first updates page) are reused while the catalog is unchanged. 0 turns the cache off.",
                0, 3600),
            Int<ReadModelOptions>(rm, o => o.CacheMaxEntries, Caching, "Cached answers",
                "Most cached answers kept in memory before old ones are dropped.", 16, 100_000),
            Seconds<ReadModelOptions>(rm, o => o.ProjectionMaxStaleSeconds, Caching, "App order: stale limit",
                "How old the app ordering may be and still be served while it is refreshed in the background. 0 always waits for a fresh one.",
                0, 86_400),
            Seconds<ReadModelOptions>(rm, o => o.ProjectionMinRefreshIntervalSeconds, Caching, "App order: minimum refresh gap",
                "Fewest seconds between two background refreshes of the app ordering.", 0, 3600),
            Seconds<ReadModelOptions>(rm, o => o.ProjectionMaxAgeSeconds, Caching, "App order: maximum age",
                "Seconds after which the app ordering is refreshed even when the catalog has not changed.", 1, 86_400),
            Int<ReadModelOptions>(rm, o => o.ProjectionBatchSize, Caching, "App order: batch size",
                "Apps processed per batch when the app ordering is refreshed.", 100, 100_000),
        ];
    }

    [GeneratedRegex("^[A-Za-z0-9](?:[A-Za-z0-9.-]{0,98}[A-Za-z0-9])?$", RegexOptions.CultureInvariant)]
    private static partial Regex IdentifierPattern();

    /// <summary>Reverse-DNS style identifier: letters, digits, dots and hyphens.</summary>
    public static string? IdentifierCheck(string value) =>
        IdentifierPattern().IsMatch(value) ? null : "Use letters, digits, dots and hyphens only (for example com.example.repo).";

    /// <summary>An absolute https URL without user information.</summary>
    public static string? HttpsUrlCheck(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo)
            ? null
            : "Enter an https URL (or leave it empty).";

    /// <summary>A DNS host name (no scheme, port or path); a trailing dot is allowed.</summary>
    public static string? HostCheck(string value)
    {
        var host = value.TrimEnd('.');
        return host.Length is > 0 and <= 253 && Uri.CheckHostName(host) == UriHostNameType.Dns
            ? null
            : $"'{(value.Length > 60 ? value[..60] + "…" : value)}' is not a host name.";
    }

    /// <summary>Comma-separated DNS host names; empty is allowed.</summary>
    public static string? HostListCheck(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(HostCheck).FirstOrDefault(e => e is not null);

    /// <summary>A value HttpClient accepts as a User-Agent header.</summary>
    public static string? UserAgentCheck(string value)
    {
        using var request = new HttpRequestMessage();
        return request.Headers.UserAgent.TryParseAdd(value) ? null : "This is not a valid User-Agent header (product/version (comment)).";
    }
}
