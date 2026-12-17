namespace IPAHub.Infrastructure.Operations;

/// <summary>Source discovery (spec §5). New candidates are never approved automatically unless their host is listed here.</summary>
public sealed class DiscoveryOptions
{
    public const string Section = "Discovery";
    /// <summary>Hosts whose validated candidates become sources without review. Default empty. Even then the source
    /// gets RightsState Unknown, so nothing it lists is published until a human states the rights.</summary>
    public string[] AutoApproveHosts { get; set; } = [];
    /// <summary>New candidates recorded per discovery run.</summary>
    public int MaxCandidatesPerRun { get; set; } = 200;
    /// <summary>How often every active source is re-read for links to other sources (spec §6: 6 hours).</summary>
    public int IntervalHours { get; set; } = 6;
    /// <summary>Validation attempts for transient failures before a candidate is rejected.</summary>
    public int ValidationAttempts { get; set; } = 3;
}

/// <summary>Download link availability checks (spec §9).</summary>
public sealed class DownloadCheckOptions
{
    public const string Section = "DownloadChecks";
    public bool Enabled { get; set; } = true;
    /// <summary>Probe budget per rolling hour, across all workers.</summary>
    public int MaxPerHour { get; set; } = 600;
    public int BatchSize { get; set; } = 200;
    public int ProbeDeadlineSeconds { get; set; } = 20;
    /// <summary>Probes in flight per batch (the fetcher's global and per-host limits still apply).</summary>
    public int ProbeConcurrency { get; set; } = 4;
}

/// <summary>Bounded history (spec §8, §15). Audit logs are never pruned.</summary>
public sealed class RetentionOptions
{
    public const string Section = "Retention";
    public int FetchHistoryDays { get; set; } = 90;
    /// <summary>Fetch history rows kept per source regardless of age.</summary>
    public int FetchHistoryKeepPerSource { get; set; } = 50;
    public int JobExecutionDays { get; set; } = 30;
    /// <summary>Succeeded and cancelled jobs.</summary>
    public int FinishedJobDays { get; set; } = 7;
    public int DownloadCheckDays { get; set; } = 30;
    /// <summary>Sent and failed notification outbox rows.</summary>
    public int NotificationDays { get; set; } = 30;
    /// <summary>Rows per DELETE statement.</summary>
    public int BatchSize { get; set; } = 5000;
}

/// <summary>Health evaluation and incidents (spec §15).</summary>
public sealed class HealthOptions
{
    public const string Section = "Health";
    /// <summary>Seconds between evaluations (spec §6: health sampling every minute).</summary>
    public int IntervalSeconds { get; set; } = 60;
    public int SourceFailureThreshold { get; set; } = 6;
    public double PublicationStaleHours { get; set; } = 2;
    public double BackupMaxAgeHours { get; set; } = 36;
    /// <summary>Consecutive evaluations that must see a condition before its incident opens (hysteresis; at least 1).</summary>
    public int OpenAfterEvaluations { get; set; } = 2;
    /// <summary>Consecutive evaluations of the kind that must not see the condition before its incident resolves (at least 1).</summary>
    public int ResolveAfterEvaluations { get; set; } = 3;
}

/// <summary>
/// Database outage alerts (spec §15 "alerts on DB failure"). Section <c>Health:DatabaseAlerts</c>. Independent of MySQL:
/// the database is probed with <c>SELECT 1</c>, the state is kept in memory and messages go straight to the channels listed
/// here through <see cref="NotificationSender"/>, bypassing the outbox. Channels configured in the admin UI that subscribe
/// to incident events are also used, from a copy cached while the database was reachable.
/// Example: <c>"Health": { "DatabaseAlerts": { "Channels": [ { "Kind": "Telegram", "SecretRef": "Notifications:Telegram:Ops", "Target": "-100123" } ] } }</c>.
/// </summary>
public sealed class DatabaseAlertOptions
{
    public const string Section = "Health:DatabaseAlerts";
    public bool Enabled { get; set; } = true;
    /// <summary>Seconds between probes.</summary>
    public int ProbeSeconds { get; set; } = 30;
    /// <summary>Probe deadline (connect + query).</summary>
    public int ProbeTimeoutSeconds { get; set; } = 10;
    /// <summary>Consecutive failed probes before the outage is declared (3 × 30 s = 90 s by default).</summary>
    public int FailuresToAlert { get; set; } = 3;
    /// <summary>Consecutive successful probes before the outage is over.</summary>
    public int SuccessesToRecover { get; set; } = 2;
    /// <summary>While the outage lasts, a reminder per channel at most this often.</summary>
    public int ReminderMinutes { get; set; } = 360;
    /// <summary>Rate limit: at most one message per channel within this many seconds, whatever happens (flapping outages
    /// coalesce into the state current when the window ends). A failed delivery is retried after the same interval.</summary>
    public int MinMessageIntervalSeconds { get; set; } = 300;
    /// <summary>Also notify the enabled database channels subscribed to incident events (cached while the database is up).</summary>
    public bool UseDatabaseChannels { get; set; } = true;
    /// <summary>Minutes between refreshes of the cached database channel list.</summary>
    public int ChannelRefreshMinutes { get; set; } = 5;
    public List<DatabaseAlertChannel> Channels { get; set; } = [];
}

/// <summary>A notification channel from configuration. <see cref="SecretRef"/> names a configuration key under
/// <see cref="NotificationOptions.SecretRefPrefix"/> holding the bot token or webhook URL, never the secret itself.</summary>
public sealed class DatabaseAlertChannel
{
    public string Kind { get; set; } = "";
    public string SecretRef { get; set; } = "";
    public string? Target { get; set; }
}

/// <summary>Telegram / Discord delivery (spec §15).</summary>
public sealed class NotificationOptions
{
    public const string Section = "Notifications";
    public int MaxAttempts { get; set; } = 8;
    public int BatchSize { get; set; } = 50;
    public int TimeoutSeconds { get; set; } = 15;
    /// <summary>A channel's SecretRef must name a configuration key under this prefix, so a channel can never be
    /// pointed at unrelated secrets such as the database connection string.</summary>
    public string SecretRefPrefix { get; set; } = "Notifications:";
}

/// <summary>Prometheus scraping (spec §15). Off by default; only loopback or the listed networks may scrape.</summary>
public sealed class MetricsOptions
{
    public const string Section = "Metrics";
    public bool Enabled { get; set; }
    /// <summary>CIDR ranges allowed to scrape /metrics besides loopback.</summary>
    public string[] AllowedNetworks { get; set; } = [];
}
