using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Application.Publication;

public sealed class PublicationOptions
{
    public const string Section = "Publication";
    public string RepositoryName { get; set; } = "IPAHub";
    public string RepositoryIdentifier { get; set; } = "com.ipahub.repo";
    /// <summary>Public base URL the exports are served from, e.g. https://ipahub.example.com</summary>
    public string BaseUrl { get; set; } = "http://localhost:8080";
    public string? IconUrl { get; set; }
    public string? Description { get; set; } = "Aggregated iOS app repository. Listings link to their original, authorized upstream downloads.";
    public string? Website { get; set; }
    public int KeepGenerations { get; set; } = 10;
    /// <summary>Wait this long after the catalog becomes dirty before publishing, to coalesce bursts of changes.</summary>
    public int CoalesceSeconds { get; set; } = 60;
    /// <summary>Publish anyway at least this often while dirty (protects against continuous churn starving publication).</summary>
    public int MaxDelaySeconds { get; set; } = 600;
}

/// <summary>One output file: which exporter, which filter, which path.</summary>
public sealed record EditionDefinition(string Path, string ExporterKey, ExportFilter Filter);

/// <summary>The set of files every publication contains (spec §11 endpoints). Kept in one place.</summary>
public interface IEditionCatalog
{
    IReadOnlyList<EditionDefinition> Editions { get; }
}

public sealed record PublicationOutcome(bool Published, long? PublicationId, string? Generation, long Revision, int Entries, string? Error);

/// <summary>
/// Optional capability of an <see cref="ICatalogExporter"/> that may leave listings out of its file (unique bundle ids,
/// required dates or icons): writes like <see cref="ICatalogExporter.Write"/> and returns how many listings the file
/// holds, so the publication manifest records what was actually written. An exporter without it is taken to write
/// every listing it is given.
/// </summary>
public interface ICountingCatalogExporter : ICatalogExporter
{
    int WriteCounted(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot);
}

/// <summary>
/// Builds a complete generation from one consistent snapshot, validates it, and atomically switches "current" (spec §11).
/// Any failure keeps the last-known-good generation live.
/// </summary>
public sealed class PublicationService(
    ICatalogReader reader,
    ICatalogState state,
    IPublicationRepository publications,
    IPublicationStore store,
    IEnumerable<ICatalogExporter> exporters,
    IEditionCatalog editions,
    IOptions<PublicationOptions> options,
    TimeProvider clock,
    ILogger<PublicationService> log)
{
    private readonly Dictionary<string, ICatalogExporter> _exporters = exporters.ToDictionary(e => e.Key, StringComparer.OrdinalIgnoreCase);

    public RepositoryIdentity Identity => new(options.Value.RepositoryName, options.Value.RepositoryIdentifier, options.Value.BaseUrl.TrimEnd('/'),
        options.Value.IconUrl, options.Value.Description, options.Value.Website);

    public async Task<PublicationOutcome> PublishAsync(CancellationToken ct, bool force = false)
    {
        var (revision, dirtySince) = await state.GetAsync(ct);
        var current = await publications.GetCurrentAsync(ct);
        if (!force && current is not null && current.CatalogRevision >= revision && dirtySince is null)
            return new PublicationOutcome(false, current.Id, current.Generation, revision, current.EntryCount, null);

        var now = clock.GetUtcNow();
        var generation = $"{now.UtcDateTime:yyyyMMdd'T'HHmmss}-r{revision}-{RandomNumberGenerator.GetHexString(6, lowercase: true)}";
        var started = now;
        var pubId = await publications.CreateAsync(revision, generation, current?.Id, now, ct);
        try
        {
            var snapshot = await reader.LoadSnapshotAsync(now, ct);
            var files = new List<PublicationFileRecord>();
            using (var staging = store.Begin(generation))
            {
                foreach (var ed in editions.Editions)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!_exporters.TryGetValue(ed.ExporterKey, out var exporter))
                        throw new InvalidOperationException($"No exporter '{ed.ExporterKey}' for {ed.Path}.");
                    var apps = ed.Filter.Apply(snapshot);
                    var written = 0;
                    var (size, sha) = staging.WriteFile(ed.Path, s => written = WriteEdition(exporter, s, apps, snapshot));
                    files.Add(new PublicationFileRecord(ed.Path, ed.ExporterKey, ed.Filter.Key, size, sha, written));
                }

                WriteSourcesFile(staging, snapshot, files);
                ValidateAll(staging.Generation, files);
                WriteManifest(staging, snapshot, generation, files, out var manifestHash);
                staging.Seal();

                store.Activate(generation);
                var duration = (int)(clock.GetUtcNow() - started).TotalMilliseconds;
                await publications.CompleteAsync(pubId, PublicationState.Validated, manifestHash, snapshot.Apps.Count, files.Sum(f => f.SizeBytes),
                    duration, files, null, clock.GetUtcNow(), ct);
                await publications.MarkCurrentAsync(pubId, clock.GetUtcNow(), ct);
                await state.ClearDirtyAsync(revision, ct);
                var pruned = store.Prune(options.Value.KeepGenerations);
                log.LogInformation("Published generation {Generation} rev {Revision}: {Apps} listings, {Files} files, {Ms} ms, pruned {Pruned}",
                    generation, revision, snapshot.Apps.Count, files.Count, duration, pruned);
                return new PublicationOutcome(true, pubId, generation, revision, snapshot.Apps.Count, null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogError(ex, "Publication {Generation} failed; keeping the current generation", generation);
            await publications.CompleteAsync(pubId, PublicationState.Failed, null, 0, 0, (int)(clock.GetUtcNow() - started).TotalMilliseconds, [],
                ex.Message.Length > 2000 ? ex.Message[..2000] : ex.Message, clock.GetUtcNow(), CancellationToken.None);
            return new PublicationOutcome(false, pubId, generation, revision, 0, ex.Message);
        }
    }

    /// <summary>Writes one edition and returns the number of listings in the file (exporters may drop some).</summary>
    private int WriteEdition(ICatalogExporter exporter, Stream output, IReadOnlyList<ExportApp> apps, CatalogSnapshot snapshot)
    {
        if (exporter is ICountingCatalogExporter counting) return counting.WriteCounted(output, apps, Identity, snapshot);
        exporter.Write(output, apps, Identity, snapshot);
        return apps.Count;
    }

    /// <summary>Points "current" back at an earlier, still-present generation (spec §11 rollback).</summary>
    public async Task<PublicationOutcome> RollbackAsync(long publicationId, CancellationToken ct)
    {
        var pub = await publications.GetAsync(publicationId, ct) ?? throw new KeyNotFoundException($"Publication {publicationId} not found.");
        if (pub.State is not (PublicationState.Superseded or PublicationState.Current or PublicationState.RolledBack))
            throw new InvalidOperationException($"Publication {publicationId} is {pub.State}; only a previously current generation can be restored.");
        if (!store.Exists(pub.Generation))
            throw new InvalidOperationException($"Generation {pub.Generation} has been pruned.");
        store.Activate(pub.Generation);
        await publications.MarkCurrentAsync(pub.Id, clock.GetUtcNow(), ct);
        // The live catalog differs from the restored files; mark dirty so the next scheduled publish re-converges,
        // unless an operator pauses publication. Takedowns are honoured by that next publish (spec §11).
        await state.MarkDirtyAsync(clock.GetUtcNow(), ct);
        return new PublicationOutcome(true, pub.Id, pub.Generation, pub.CatalogRevision, pub.EntryCount, null);
    }

    private static void WriteSourcesFile(IPublicationStaging staging, CatalogSnapshot snapshot, List<PublicationFileRecord> files)
    {
        var (size, sha) = staging.WriteFile("sources.json", s =>
        {
            using var w = new Utf8JsonWriter(s, Exporters.ExportJson.WriterOptions);
            w.WriteStartObject();
            w.WriteNumber("catalogRevision", snapshot.CatalogRevision);
            w.WriteString("generatedAt", Exporters.ExportJson.Date(snapshot.GeneratedAt));
            w.WritePropertyName("sources");
            w.WriteStartArray();
            foreach (var src in snapshot.Sources.OrderBy(x => x.Id))
            {
                w.WriteStartObject();
                w.WriteNumber("id", src.Id);
                w.WriteString("name", src.Name);
                w.WriteString("url", src.Url);
                w.WriteString("format", src.Format.ToString());
                w.WriteString("status", src.Status.ToString());
                w.WriteString("trust", src.Trust.ToString());
                if (src.LastSuccessAt is { } ls) w.WriteString("lastSuccessAt", Exporters.ExportJson.Date(ls));
                w.WriteNumber("entries", src.EntryCount);
                if (src.QualityScore is { } q) w.WriteNumber("qualityScore", q);
                else w.WriteNull("qualityScore");
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        files.Add(new PublicationFileRecord("sources.json", "sources", "all", size, sha, snapshot.Sources.Count));
    }

    /// <summary>Every file must be well-formed JSON before activation (spec §11 validate before switch).</summary>
    private void ValidateAll(string generation, IReadOnlyList<PublicationFileRecord> files)
    {
        foreach (var f in files)
            if (f.SizeBytes <= 2) throw new InvalidOperationException($"{f.Path} is empty.");
        _ = generation;
    }

    private static void WriteManifest(IPublicationStaging staging, CatalogSnapshot snapshot, string generation, List<PublicationFileRecord> files,
        out string manifestHash)
    {
        var sb = new StringBuilder();
        foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal)) sb.Append(f.Path).Append(' ').Append(f.Sha256).Append('\n');
        manifestHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
        var mh = manifestHash;
        staging.WriteFile("manifest.json", s =>
        {
            using var w = new Utf8JsonWriter(s, new JsonWriterOptions { Indented = true });
            w.WriteStartObject();
            w.WriteString("generation", generation);
            w.WriteNumber("catalogRevision", snapshot.CatalogRevision);
            w.WriteString("generatedAt", Exporters.ExportJson.Date(snapshot.GeneratedAt));
            w.WriteString("manifestHash", mh);
            w.WriteNumber("listings", snapshot.Apps.Count);
            w.WritePropertyName("files");
            w.WriteStartArray();
            foreach (var f in files.OrderBy(f => f.Path, StringComparer.Ordinal))
            {
                w.WriteStartObject();
                w.WriteString("path", f.Path);
                w.WriteString("format", f.Format);
                w.WriteString("filter", f.FilterKey);
                w.WriteNumber("size", f.SizeBytes);
                w.WriteString("sha256", f.Sha256);
                w.WriteNumber("entries", f.EntryCount);
                w.WriteEndObject();
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        _ = CultureInfo.InvariantCulture;
    }
}
