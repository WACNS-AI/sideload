using System.Text.Json;
using IPAHub.Domain;

namespace IPAHub.Application.Sources;

/// <summary>Bounds applied while reading an upstream document (spec §14). All adapters must honour them.</summary>
public sealed record ParseLimits
{
    public int MaxEntries { get; init; } = 20_000;
    public int MaxVersionsPerEntry { get; init; } = 200;
    public int MaxDepth { get; init; } = 64;
    public int MaxStringLength { get; init; } = 16_384;
    public int MaxScreenshotsPerEntry { get; init; } = 10;
    /// <summary>Issues kept per parse; beyond this one "issue_limit" issue is added. Stops a hostile document of
    /// millions of junk entries from producing millions of issue records.</summary>
    public int MaxIssues { get; init; } = 500;
    /// <summary>Linked source URLs kept per document.</summary>
    public int MaxLinkedSources { get; init; } = 1_000;
    public static ParseLimits Default { get; } = new();
}

/// <summary>Source-level metadata read from the document header.</summary>
public sealed record ParsedSourceMeta(
    string? Name,
    string? Identifier,
    string? Description,
    string? IconUrl,
    string? Website,
    string? SchemaVersion);

/// <summary>One downloadable build as an upstream lists it. Unknown fields stay null — never invented (spec §7).</summary>
public sealed record ParsedVersion(
    string VersionRaw,
    string? BuildRaw,
    DateTimeOffset? ReleaseDate,
    string? DownloadUrl,
    long? SizeBytes,
    string? MinOS,
    string? Sha256Claimed,
    string? Changelog);

/// <summary>One app entry (one bundle ID / variant as listed by one source).</summary>
public sealed record ParsedEntry
{
    public required string Name { get; init; }
    public required string BundleId { get; init; }
    public string? ExternalEntryId { get; init; }
    public string? Developer { get; init; }
    public string? Subtitle { get; init; }
    public string? Description { get; init; }
    public string? IconUrl { get; init; }
    /// <summary>Upstream category text as given; classification maps it later.</summary>
    public string? CategoryHint { get; init; }
    /// <summary>Upstream hint that this is a modified/tweaked build (section name, explicit flag). Never inferred from names alone.</summary>
    public ModificationType ModificationHint { get; init; } = ModificationType.Unknown;
    /// <summary>Label that distinguishes this variant from others with the same bundle ID, if the upstream gives one.</summary>
    public string? VariantHint { get; init; }
    public IReadOnlyList<string> Screenshots { get; init; } = [];
    public IReadOnlyList<string> Tags { get; init; } = [];
    public required IReadOnlyList<ParsedVersion> Versions { get; init; }
    /// <summary>Source-specific fields worth keeping, as bounded JSON (spec §7).</summary>
    public string? RawJson { get; init; }
}

public sealed record ParseIssue(string Path, string Code, string Message);

public sealed record ParsedSource(
    SourceFormat Format,
    string AdapterVersion,
    ParsedSourceMeta Meta,
    IReadOnlyList<ParsedEntry> Entries,
    IReadOnlyList<ParseIssue> Issues,
    /// <summary>Other source URLs the document links to (aggregators); for discovery only.</summary>
    IReadOnlyList<string> LinkedSources);

/// <summary>Reads one upstream schema. Implementations are pure: no I/O, no clock, no randomness.</summary>
public interface ISourceAdapter
{
    SourceFormat Format { get; }
    string Version { get; }

    /// <summary>Confidence 0–100 that the document is in this adapter's format. Used for detection.</summary>
    int Detect(JsonElement root);

    /// <summary>Parses the document. Invalid entries are skipped and reported as issues; the call throws
    /// <see cref="SourceFormatException"/> only when the document as a whole is unusable (or, for formats that need
    /// it, when <paramref name="context"/> lacks a required setting). Formats whose documents carry all identity fields
    /// ignore <paramref name="context"/>.</summary>
    ParsedSource Parse(JsonElement root, ParseLimits limits, AdapterContext? context = null);
}

public sealed class SourceFormatException(string message) : Exception(message);
