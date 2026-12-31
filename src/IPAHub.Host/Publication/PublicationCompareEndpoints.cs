using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Host.Admin;
using IPAHub.Host.Shared;
using Microsoft.OpenApi;

namespace IPAHub.Host.Publication;

/// <summary>
/// GET /api/v1/admin/publications/compare?from={id}&amp;to={id} (policy admin.read): per-file differences between the
/// manifests of two publications' generations, read from disk (manifest.json of each generation): added, removed,
/// changed and unchanged files with their size, SHA-256 and entry counts. Read-only, nothing is audited.
/// <para>400 when an id is missing or not a positive integer, 404 when a publication does not exist, 409 when its
/// generation is no longer on disk (pruned, or never sealed because the build failed) or its manifest is unreadable.</para>
/// <para>Values a manifest does not carry stay null (unknown), never zero.</para>
/// </summary>
public static class PublicationCompareEndpoints
{
    public const string Route = AdminEndpoints.Prefix + "/publications/compare";

    private static readonly ConditionalWeakTable<IEndpointRouteBuilder, object> Mapped = new();

    /// <summary>Maps the compare route in its own group. Idempotent per route builder, so a second call (for example an
    /// explicit wiring in the host besides <see cref="PublicationEndpoints.MapPublicationFiles"/>) maps nothing.</summary>
    public static IEndpointRouteBuilder MapPublicationCompare(this IEndpointRouteBuilder app)
    {
        if (!Mapped.TryAdd(app, new object())) return app;
        var group = app.MapGroup(AdminEndpoints.Prefix + "/publications").WithTags(ApiDocs.AdminOperationsTag).RequireAuthorization(Policies.AdminRead);
        group.MapGet("/compare", (string? from, string? to, IPublicationRepository publications, IPublicationStore store, CancellationToken ct) =>
                CompareAsync(from, to, publications, store, ct))
            .WithName("ComparePublications")
            .WithSummary("Compare the files of two publications: added, removed, changed and unchanged.")
            .Produces<PublicationCompareDto>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status403Forbidden)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status409Conflict)
            .AddOpenApiOperationTransformer((operation, _, _) =>
            {
                DescribeIdParameters(operation);
                return Task.CompletedTask;
            });
        return app;
    }

    /// <summary>The ids bind as strings so that a missing or malformed one gets this endpoint's own 400; the document
    /// describes what the contract requires: both present, positive 64-bit integers.</summary>
    internal static void DescribeIdParameters(OpenApiOperation operation)
    {
        operation.Parameters ??= [];
        foreach (var (name, description) in new[] { ("from", "Id of the publication to compare from."), ("to", "Id of the publication to compare to.") })
        {
            var described = new OpenApiParameter
            {
                Name = name,
                In = ParameterLocation.Query,
                Required = true,
                Description = description,
                Schema = new OpenApiSchema { Type = JsonSchemaType.Integer, Format = "int64", Minimum = "1" },
            };
            var index = -1;
            for (var i = 0; i < operation.Parameters.Count; i++)
                if (operation.Parameters[i].In == ParameterLocation.Query && string.Equals(operation.Parameters[i].Name, name, StringComparison.Ordinal))
                    index = i;
            if (index >= 0) operation.Parameters[index] = described;
            else operation.Parameters.Add(described);
        }
    }

    internal static async Task<IResult> CompareAsync(string? from, string? to, IPublicationRepository publications, IPublicationStore store,
        CancellationToken ct)
    {
        if (!TryParseId(from, out var fromId) || !TryParseId(to, out var toId))
            return Problem(StatusCodes.Status400BadRequest, "Invalid request", "Both 'from' and 'to' must be publication ids (positive integers).");

        var fromRecord = await publications.GetAsync(fromId, ct);
        if (fromRecord is null) return Problem(StatusCodes.Status404NotFound, "Not found", $"Publication {fromId} not found.");
        var toRecord = await publications.GetAsync(toId, ct);
        if (toRecord is null) return Problem(StatusCodes.Status404NotFound, "Not found", $"Publication {toId} not found.");

        var (fromManifest, fromError) = LoadManifest(store, fromRecord);
        if (fromManifest is null) return Problem(StatusCodes.Status409Conflict, "Conflict", fromError);
        var (toManifest, toError) = LoadManifest(store, toRecord);
        if (toManifest is null) return Problem(StatusCodes.Status409Conflict, "Conflict", toError);

        return Results.Ok(PublicationManifestComparer.Compare(fromRecord, fromManifest, toRecord, toManifest));
    }

    private static bool TryParseId(string? value, out long id) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id > 0;

    private static (PublicationManifest? Manifest, string? Error) LoadManifest(IPublicationStore store, PublicationRecord record)
    {
        var path = store.Resolve(record.Generation, "manifest.json");
        if (path is null)
            return (null, $"Generation {record.Generation} of publication {record.Id} is not on disk (pruned, or never sealed).");
        try
        {
            using var stream = File.OpenRead(path);
            var manifest = PublicationManifest.Parse(stream);
            return manifest is null
                ? (null, $"The manifest of publication {record.Id} is not a manifest object.")
                : (manifest, null);
        }
        catch (JsonException)
        {
            return (null, $"The manifest of publication {record.Id} is not valid JSON.");
        }
        catch (FileNotFoundException)
        {
            return (null, $"Generation {record.Generation} of publication {record.Id} is not on disk (pruned, or never sealed).");
        }
        catch (DirectoryNotFoundException)
        {
            return (null, $"Generation {record.Generation} of publication {record.Id} is not on disk (pruned, or never sealed).");
        }
    }

    private static IResult Problem(int status, string title, string? detail) => Results.Problem(statusCode: status, title: title, detail: detail);
}

/// <summary>One file as a generation's manifest.json lists it. Null means the manifest does not say.</summary>
public sealed record PublicationManifestFile(string Path, string? Format, string? Filter, long? Size, string? Sha256, int? Entries);

/// <summary>The parts of a generation's manifest.json that a comparison uses (written by PublicationService at seal time).</summary>
public sealed record PublicationManifest(string? ManifestHash, int? Listings, IReadOnlyList<PublicationManifestFile> Files)
{
    /// <summary>Reads a manifest. Returns null when the document is not an object with a "files" array; throws
    /// <see cref="JsonException"/> when it is not JSON. Entries without a string "path" are skipped; a repeated path
    /// keeps its first entry. A "sha256" that is not 64 hex digits is treated as unknown.</summary>
    public static PublicationManifest? Parse(Stream utf8Json)
    {
        using var doc = JsonDocument.Parse(utf8Json);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("files", out var files) || files.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<PublicationManifestFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in files.EnumerateArray())
        {
            if (f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("path", out var p) || p.ValueKind != JsonValueKind.String) continue;
            var path = p.GetString()!;
            if (path.Length == 0 || !seen.Add(path)) continue;
            list.Add(new PublicationManifestFile(path, Str(f, "format"), Str(f, "filter"), Int64(f, "size"), Sha(f), Int32(f, "entries")));
        }

        return new PublicationManifest(Sha(root, "manifestHash"), Int32(root, "listings"), list);
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static long? Int64(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) && n >= 0 ? n : null;

    private static int? Int32(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) && n >= 0 ? n : null;

    private static string? Sha(JsonElement e, string name = "sha256") =>
        Str(e, name) is { Length: 64 } hex && hex.All(Uri.IsHexDigit) ? hex.ToLowerInvariant() : null;
}

/// <summary>How a file differs between the two generations.</summary>
public enum PublicationFileChange
{
    /// <summary>Only in the "to" generation.</summary>
    Added,
    /// <summary>Only in the "from" generation.</summary>
    Removed,
    /// <summary>In both, with different content.</summary>
    Changed,
    /// <summary>In both, byte-identical (same SHA-256).</summary>
    Unchanged,
    /// <summary>In both, but a manifest lacks the hash and the sizes and entry counts that are known do not differ.</summary>
    Unknown,
}

/// <summary>One side of a comparison: the publication row and what its manifest says.</summary>
public sealed record PublicationCompareSideDto(long Id, string Generation, string State, long CatalogRevision, DateTimeOffset CreatedAt,
    string? ManifestHash, int? Listings, int FileCount, long? TotalBytes);

/// <summary>One file. <c>change</c> is a <see cref="PublicationFileChange"/> name; deltas are "to" minus "from" and null
/// unless both sides know the value; <c>shaChanged</c> is null unless both hashes are known.</summary>
public sealed record PublicationFileDiffDto(string Path, string Change, long? FromSize, long? ToSize, long? SizeDelta, string? FromSha256,
    string? ToSha256, bool? ShaChanged, int? FromEntries, int? ToEntries, int? EntriesDelta);

/// <summary>Counts per change kind; <c>sizeDelta</c> is null unless both total sizes are known. <c>identical</c> is true
/// when every file is unchanged and none was added or removed.</summary>
public sealed record PublicationCompareSummaryDto(int Added, int Removed, int Changed, int Unchanged, int Unknown, long? SizeDelta,
    bool Identical);

/// <summary>Response of GET /api/v1/admin/publications/compare; <c>files</c> is ordered by path (ordinal).</summary>
public sealed record PublicationCompareDto(PublicationCompareSideDto From, PublicationCompareSideDto To, PublicationCompareSummaryDto Summary,
    IReadOnlyList<PublicationFileDiffDto> Files);

/// <summary>The pure comparison of two manifests.</summary>
public static class PublicationManifestComparer
{
    public static PublicationCompareDto Compare(PublicationRecord fromRecord, PublicationManifest from, PublicationRecord toRecord, PublicationManifest to)
    {
        var fromFiles = from.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var toFiles = to.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
        var diffs = fromFiles.Keys.Union(toFiles.Keys, StringComparer.Ordinal).Order(StringComparer.Ordinal)
            .Select(path => Diff(path, fromFiles.GetValueOrDefault(path), toFiles.GetValueOrDefault(path)))
            .ToList();

        int Count(PublicationFileChange c) => diffs.Count(d => d.Change == c.ToString());
        var fromSide = Side(fromRecord, from);
        var toSide = Side(toRecord, to);
        var summary = new PublicationCompareSummaryDto(
            Count(PublicationFileChange.Added), Count(PublicationFileChange.Removed), Count(PublicationFileChange.Changed),
            Count(PublicationFileChange.Unchanged), Count(PublicationFileChange.Unknown),
            Delta(fromSide.TotalBytes, toSide.TotalBytes),
            diffs.All(d => d.Change == nameof(PublicationFileChange.Unchanged)));
        return new PublicationCompareDto(fromSide, toSide, summary, diffs);
    }

    private static PublicationCompareSideDto Side(PublicationRecord record, PublicationManifest manifest)
    {
        long? total = manifest.Files.All(f => f.Size is not null) ? manifest.Files.Sum(f => f.Size!.Value) : null;
        return new PublicationCompareSideDto(record.Id, record.Generation, record.State.ToString(), record.CatalogRevision, record.CreatedAt,
            manifest.ManifestHash ?? record.ManifestHash, manifest.Listings, manifest.Files.Count, total);
    }

    private static PublicationFileDiffDto Diff(string path, PublicationManifestFile? from, PublicationManifestFile? to)
    {
        var change = (from, to) switch
        {
            (null, _) => PublicationFileChange.Added,
            (_, null) => PublicationFileChange.Removed,
            ({ Sha256: { } a }, { Sha256: { } b }) => a == b ? PublicationFileChange.Unchanged : PublicationFileChange.Changed,
            _ => Differs(from!.Size, to!.Size) || Differs(from.Entries, to.Entries) ? PublicationFileChange.Changed : PublicationFileChange.Unknown,
        };
        bool? shaChanged = from?.Sha256 is { } fs && to?.Sha256 is { } ts ? fs != ts : null;
        return new PublicationFileDiffDto(path, change.ToString(), from?.Size, to?.Size, Delta(from?.Size, to?.Size), from?.Sha256, to?.Sha256,
            shaChanged, from?.Entries, to?.Entries, Delta(from?.Entries, to?.Entries));
    }

    private static bool Differs<T>(T? a, T? b) where T : struct, IEquatable<T> => a is { } x && b is { } y && !x.Equals(y);

    private static long? Delta(long? from, long? to) => from is { } a && to is { } b ? b - a : null;

    private static int? Delta(int? from, int? to) => from is { } a && to is { } b ? b - a : null;
}
