namespace IPAHub.Infrastructure.Admin;

// Admin request/response shapes that are not part of IPAHub.Contracts (the shared contracts are owned elsewhere).
// JSON is camelCase like every other API body.

/// <summary>POST /api/v1/admin/catalog/unmerge: clears MergedIntoId so the application is listed on its own again.</summary>
public sealed record UnmergeApplicationRequest(long ApplicationId, string Reason);

/// <summary>Result of a moderation, split, merge or correction: the application as it now is.</summary>
public sealed record AdminApplicationView(long Id, string BundleId, string Name, string? Description, string? IconUrl, string Category,
    bool CategoryLocked, long? MergedIntoId, int VariantCount, DateTimeOffset UpdatedAt);

public sealed record AdminVariantView(long Id, long ApplicationId, string Key, string Label, string Modification, string Provenance,
    DateTimeOffset UpdatedAt);

/// <summary>Moderation outcome: how many version-source observations changed eligibility.</summary>
public sealed record ModerationResultView(string TargetType, long TargetId, string Action, int Affected, bool PublishQueued);

/// <summary>202 body for queued work (refresh, generate).</summary>
public sealed record QueuedView(string Job, long? EntityId, bool Created);

/// <summary>Moderation target kinds. An observation is addressed by its download link id (one row per version, source
/// and URL), which identifies the version-source pair it belongs to.</summary>
public static class ModerationTargets
{
    public const string Observation = "observation";
    public const string Version = "version";
    public const string Variant = "variant";
    public const string Application = "application";
    public const string Source = "source";

    public static readonly IReadOnlyList<string> All = [Observation, Version, Variant, Application, Source];
}

public static class ModerationActionNames
{
    public const string Exclude = "exclude";
    public const string Include = "include";
    public const string Takedown = "takedown";
    public const string Restore = "restore";

    public static readonly IReadOnlyList<string> All = [Exclude, Include, Takedown, Restore];
}

/// <summary>Bulk actions on sources (spec §13: bulk changes preview the affected count).</summary>
public static class BulkActions
{
    public const string Enable = "enable";
    public const string Disable = "disable";
    public const string Quarantine = "quarantine";
    public const string Retire = "retire";
    public const string Refresh = "refresh";

    public static readonly IReadOnlyList<string> All = [Enable, Disable, Quarantine, Retire, Refresh];
}

/// <summary>States a report can be closed with.</summary>
public static class ReportStates
{
    public const string Open = "Open";
    public static readonly IReadOnlyList<string> Closed = ["Resolved", "Dismissed", "Duplicate"];
}
