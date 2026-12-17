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
