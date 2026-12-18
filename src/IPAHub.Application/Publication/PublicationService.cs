using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication.Custom;
using IPAHub.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Application.Publication;

public sealed class PublicationOptions
{
    public const string Section = "Publication";
    public string RepositoryName { get; set; } = "Sideload";
    /// <summary>Identifier of repo.json; every other edition appends its own suffix (<see cref="EditionDefinition.Identifier"/>).</summary>
    public string RepositoryIdentifier { get; set; } = "com.wacns.sideload";
    /// <summary>Public base URL the exports are served from. Production sets it (https://sideload.wacns.com).</summary>
    public string BaseUrl { get; set; } = "http://localhost:8080";
    public string? IconUrl { get; set; }
    public string? Description { get; set; } =
        "Sideload by WACNS: an aggregated iOS app repository. Listings link to their original, authorized upstream downloads.";
    public string? Website { get; set; }
    public int KeepGenerations { get; set; } = 10;
    /// <summary>Wait this long after the catalog becomes dirty before publishing, to coalesce bursts of changes.</summary>
    public int CoalesceSeconds { get; set; } = 60;
    /// <summary>Publish anyway at least this often while dirty (protects against continuous churn starving publication).</summary>
    public int MaxDelaySeconds { get; set; } = 600;
}

/// <summary>One output file: which exporter, which filter, which path.</summary>
public sealed record EditionDefinition(string Path, string ExporterKey, ExportFilter Filter)
{
    /// <summary>
    /// The repository identifier this file declares. Installers that key sources by identifier (AltStore, SideStore)
    /// can only hold several editions side by side when each has its own: repo.json keeps the base identifier, every
    /// other file appends its name, e.g. repo.games.json → {base}.games and repo.full.json → {base}.full.
    /// </summary>
    public string Identifier(string baseIdentifier)
    {
        var name = Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? Path[..^5] : Path;
        if (name == "repo") return baseIdentifier;
        if (name.StartsWith("repo.", StringComparison.Ordinal)) name = name[5..];
        var suffix = new StringBuilder(name.Length);
        foreach (var ch in name.ToLowerInvariant()) suffix.Append(ch is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' ? ch : '-');
        return baseIdentifier + "." + suffix;
    }

    /// <summary>The URL this file is served from, written as its <c>sourceURL</c>.</summary>
    public string SourceUrl(string baseUrl) => baseUrl.TrimEnd('/') + "/" + Path;
}

/// <summary>The set of files every publication contains (spec §11 endpoints). Kept in one place.</summary>
public interface IEditionCatalog
{
    IReadOnlyList<EditionDefinition> Editions { get; }
}

public sealed record PublicationOutcome(bool Published, long? PublicationId, string? Generation, long Revision, int Entries, string? Error);

/// <summary>
/// Optional capability of an <see cref="ICatalogExporter"/> that may leave listings out of its file (duplicate bundle
/// IDs, or listings with no dated version where dates are required; a missing icon is replaced by a placeholder, never
/// dropped): writes like <see cref="ICatalogExporter.Write"/> with the given <c>sourceURL</c> (the format's own static
/// file when null) and returns how many listings the file holds, so the publication manifest records what was
/// actually written. An exporter without it is taken to write every listing it is given.
/// </summary>
public interface ICountingCatalogExporter : ICatalogExporter
{
    int WriteCounted(Stream output, IReadOnlyList<ExportApp> apps, RepositoryIdentity identity, CatalogSnapshot snapshot, string? sourceUrl = null);
}

/// <summary>
/// Builds a complete generation from one consistent snapshot, validates it, and atomically switches "current" (spec §11).
/// Any failure before the switch keeps the last-known-good generation live. Publication and rollback are serialized by
/// <see cref="IPublicationControl"/>; a rollback pins the restored generation until an operator unpins it or a later
/// takedown, exclusion or source revocation makes it ineligible.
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
    ILogger<PublicationService> log,
    IPublicationControl? control = null)
{
    /// <summary>How long a publication waits for a rollback (or another instance's publication) to finish.</summary>
    public static readonly TimeSpan PublishLockWait = TimeSpan.FromSeconds(30);

    /// <summary>How long a rollback waits for an in-flight publication before giving up (the admin request is waiting).</summary>
    public static readonly TimeSpan RollbackLockWait = TimeSpan.FromSeconds(15);

    /// <summary>Attempts to record the new generation as current after the switch before putting the previous one back.</summary>
    internal const int MarkCurrentAttempts = 3;

    private readonly Dictionary<string, ICatalogExporter> _exporters = exporters.ToDictionary(e => e.Key, StringComparer.OrdinalIgnoreCase);

    public RepositoryIdentity Identity => new(options.Value.RepositoryName, options.Value.RepositoryIdentifier, options.Value.BaseUrl.TrimEnd('/'),
        options.Value.IconUrl, options.Value.Description, options.Value.Website);

    /// <summary>The identity written into one edition: its own identifier (<see cref="EditionDefinition.Identifier"/>).</summary>
    public RepositoryIdentity EditionIdentity(EditionDefinition edition) =>
        Identity with { Identifier = edition.Identifier(options.Value.RepositoryIdentifier) };

    public async Task<PublicationOutcome> PublishAsync(CancellationToken ct, bool force = false)
    {
        IAsyncDisposable? held = null;
        if (control is not null)
        {
            held = await control.TryLockAsync(PublishLockWait, ct);
            if (held is null)
                return new PublicationOutcome(false, null, null, 0, 0, "Another publication or a rollback holds the publication lock; retrying later.");
        }

        await using (held)
            return await PublishLockedAsync(force, ct);
    }

    private async Task<PublicationOutcome> PublishLockedAsync(bool force, CancellationToken ct)
    {
        var (revision, dirtySince) = await state.GetAsync(ct);
        var current = await publications.GetCurrentAsync(ct);

        if (control is not null && await control.GetPinAsync(ct) is { } pin)
        {
            var (release, rebuild) = await PinReleaseReasonAsync(pin, current, ct);
            if (release is null)
            {
                log.LogInformation("Publication is pinned to publication {PublicationId} ({Generation}) by a rollback; not publishing revision {Revision}",
                    current!.Id, current.Generation, revision);
                return new PublicationOutcome(false, current.Id, current.Generation, revision, current.EntryCount, null);
            }

            await ReleasePinAsync(pin, release, rebuild);
            force |= rebuild;
        }

        // The DB alone cannot say the catalog is published: after a restore or a lost volume the current generation may
        // be missing on disk, and every public file would answer 503 until some unrelated change.
        var live = current is not null && store.CurrentGeneration() == current.Generation;
        if (!force && live && current!.CatalogRevision >= revision && dirtySince is null)
            return new PublicationOutcome(false, current.Id, current.Generation, revision, current.EntryCount, null);
        if (current is not null && !live)
            log.LogWarning("The current generation {Generation} is not live on disk; regenerating", current.Generation);

        var now = clock.GetUtcNow();
        var generation = $"{now.UtcDateTime:yyyyMMdd'T'HHmmss}-r{revision}-{RandomNumberGenerator.GetHexString(6, lowercase: true)}";
        var started = now;
        var pubId = await publications.CreateAsync(revision, generation, current?.Id, now, ct);
        CatalogSnapshot snapshot;
        List<PublicationFileRecord> files;
        try
        {
            snapshot = await reader.LoadSnapshotAsync(now, ct);
            files = [];
            string manifestHash;
            using (var staging = store.Begin(generation))
            {
                foreach (var ed in editions.Editions)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!_exporters.TryGetValue(ed.ExporterKey, out var exporter))
                        throw new InvalidOperationException($"No exporter '{ed.ExporterKey}' for {ed.Path}.");
                    var apps = ed.Filter.Apply(snapshot);
                    var written = 0;
                    var validator = new ExportDocumentValidator((exporter as IShapedCatalogExporter)?.Shape);
                    var (size, sha) = staging.WriteFile(ed.Path, s =>
                    {
                        using var checkedOutput = new ValidatingStream(s, validator);
                        written = WriteEdition(exporter, ed, checkedOutput, apps, snapshot);
                    });
                    // Spec §11 "validate before switch": the bytes just written are one JSON document of the exporter's
                    // shape holding exactly the listings recorded for the file.
                    validator.Complete(written, ed.Path);
                    files.Add(new PublicationFileRecord(ed.Path, ed.ExporterKey, ed.Filter.Key, size, sha, written));
                }

                WriteSourcesFile(staging, snapshot, files);
                // Custom repositories are built from the catalog a generation was published with (spec §11).
                PublishedCatalogSnapshot.WriteTo(staging, snapshot);
                WriteManifest(staging, snapshot, generation, files, AdapterVersionOf, out manifestHash);
                staging.Seal();
            }

            await publications.CompleteAsync(pubId, PublicationState.Validated, manifestHash, snapshot.Apps.Count, files.Sum(f => f.SizeBytes),
                (int)(clock.GetUtcNow() - started).TotalMilliseconds, files, null, clock.GetUtcNow(), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await RecordFailureAsync(pubId, started, "Cancelled before activation (host shutting down).");
            throw;
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Publication {Generation} failed; keeping the current generation", generation);
            await RecordFailureAsync(pubId, started, ex.Message);
            return new PublicationOutcome(false, pubId, generation, revision, 0, ex.Message);
        }

        // The switch. From here on the new generation is what clients get, so bookkeeping failures are not a failed
        // publication: they are retried, and only if the DB cannot record the switch is the previous pointer restored so
        // disk and DB never disagree. Nothing below is cancelled by a host shutdown.
        var previousOnDisk = store.CurrentGeneration();
        store.Activate(generation);
        if (!await TryMarkCurrentAsync(pubId))
        {
            if (previousOnDisk is not null && previousOnDisk != generation && store.Exists(previousOnDisk))
            {
                store.Activate(previousOnDisk);
                const string error = "The switch could not be recorded in the database; the previous generation was restored.";
                await RecordFailureAsync(pubId, started, error);
                return new PublicationOutcome(false, pubId, generation, revision, 0, error);
            }

            log.LogError("Generation {Generation} is live but could not be recorded as current; there is no previous generation to restore",
                generation);
        }

        var duration = (int)(clock.GetUtcNow() - started).TotalMilliseconds;
        try
        {
            await state.ClearDirtyAsync(revision, CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Published generation {Generation} but could not clear the dirty flag; the next tick republishes", generation);
        }

        var pruned = 0;
        try
        {
            pruned = store.Prune(options.Value.KeepGenerations);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogWarning(ex, "Pruning old generations failed after publishing {Generation}", generation);
        }

        log.LogInformation("Published generation {Generation} rev {Revision}: {Apps} listings, {Files} files, {Ms} ms, pruned {Pruned}",
            generation, revision, snapshot.Apps.Count, files.Count, duration, pruned);
        return new PublicationOutcome(true, pubId, generation, revision, snapshot.Apps.Count, null);
    }

    private async Task<bool> TryMarkCurrentAsync(long pubId)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await publications.MarkCurrentAsync(pubId, clock.GetUtcNow(), CancellationToken.None);
                return true;
            }
            catch (Exception ex) when (attempt < MarkCurrentAttempts)
            {
                log.LogWarning(ex, "Recording publication {PublicationId} as current failed (attempt {Attempt}); retrying", pubId, attempt);
                // A short real pause (not the injected clock: this is about the database recovering, not catalog time).
                await Task.Delay(TimeSpan.FromMilliseconds(200 * attempt), CancellationToken.None);
            }
            catch (Exception ex)
            {
                log.LogError(ex, "Recording publication {PublicationId} as current failed after {Attempts} attempts", pubId, attempt);
                return false;
            }
        }
    }

    private async Task RecordFailureAsync(long pubId, DateTimeOffset started, string error)
    {
        try
        {
            await publications.CompleteAsync(pubId, PublicationState.Failed, null, 0, 0, (int)(clock.GetUtcNow() - started).TotalMilliseconds, [],
                error.Length > 2000 ? error[..2000] : error, clock.GetUtcNow(), CancellationToken.None);
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Could not record publication {PublicationId} as failed", pubId);
        }
    }

    /// <summary>Writes one edition with its own identifier and sourceURL; returns the number of listings in the file
    /// (exporters may drop some).</summary>
    private int WriteEdition(ICatalogExporter exporter, EditionDefinition edition, Stream output, IReadOnlyList<ExportApp> apps, CatalogSnapshot snapshot)
    {
        var identity = EditionIdentity(edition);
        var sourceUrl = edition.SourceUrl(identity.BaseUrl);
        switch (exporter)
        {
            case ICountingCatalogExporter counting:
                return counting.WriteCounted(output, apps, identity, snapshot, sourceUrl);
            case Exporters.ISourceUrlExporter withUrl:
                withUrl.Write(output, apps, identity, snapshot, sourceUrl);
                return apps.Count;
            default:
                exporter.Write(output, apps, identity, snapshot);
                return apps.Count;
        }
    }

    // ------------------------------------------------------------------ rollback and pin

    /// <summary>The rollback pin, or null when publication is not pinned (or no publication control is configured).</summary>
    public Task<PublicationPin?> GetPinAsync(CancellationToken ct) => control?.GetPinAsync(ct) ?? Task.FromResult<PublicationPin?>(null);

    /// <summary>
    /// Points "current" back at an earlier, still-present generation and pins it (spec §11 rollback), so the scheduler
    /// does not rebuild the catalog that produced the bad export a minute later. Refused (InvalidOperationException) when
    /// a takedown, exclusion or source revocation was recorded after that generation was built: an emergency takedown
    /// overrides rollback eligibility. Waits for an in-flight publication instead of racing it.
    /// </summary>
    public async Task<PublicationOutcome> RollbackAsync(long publicationId, string? actor, CancellationToken ct)
    {
        if (control is null)
            throw new InvalidOperationException("Rollback is unavailable: no publication control (lock and pin) is configured.");
        await using var held = await control.TryLockAsync(RollbackLockWait, ct)
                               ?? throw new InvalidOperationException("A publication is being generated; retry the rollback when it has finished.");

        var pub = await publications.GetAsync(publicationId, ct) ?? throw new KeyNotFoundException($"Publication {publicationId} not found.");
        if (pub.State is not (PublicationState.Superseded or PublicationState.Current or PublicationState.RolledBack))
            throw new InvalidOperationException($"Publication {publicationId} is {pub.State}; only a previously current generation can be restored.");
        if (!store.Exists(pub.Generation))
            throw new InvalidOperationException($"Generation {pub.Generation} has been pruned.");
        if (await control.RevokedSinceAsync(pub, ct) is { } revoked)
            throw new InvalidOperationException(
                $"Publication {publicationId} cannot be restored: {revoked} An emergency takedown overrides rollback eligibility; restore a newer generation or fix forward.");

        var previous = store.CurrentGeneration();
        store.Activate(pub.Generation);
        try
        {
            await publications.MarkCurrentAsync(pub.Id, clock.GetUtcNow(), CancellationToken.None);
        }
        catch
        {
            if (previous is not null && previous != pub.Generation && store.Exists(previous)) store.Activate(previous);
            throw;
        }

        // Not marked dirty: the pin holds the restored generation until an operator unpins (which re-publishes).
        await control.SetPinAsync(new PublicationPin(pub.Id, clock.GetUtcNow(), actor), CancellationToken.None);
        log.LogWarning("Rolled back to publication {PublicationId} ({Generation}); publication is pinned until unpinned", pub.Id, pub.Generation);
        return new PublicationOutcome(true, pub.Id, pub.Generation, pub.CatalogRevision, pub.EntryCount, null);
    }

    /// <summary>Removes the rollback pin and marks the catalog dirty so the next publication re-converges with the live
    /// catalog. Returns the pin that was removed, or null when publication was not pinned.</summary>
    public async Task<PublicationPin?> UnpinAsync(CancellationToken ct)
    {
        if (control is null || await control.GetPinAsync(ct) is not { } pin) return null;
        if (!await control.ClearPinAsync(pin.PublicationId, CancellationToken.None)) return null;
        await state.MarkDirtyAsync(clock.GetUtcNow(), CancellationToken.None);
        log.LogInformation("Publication unpinned from publication {PublicationId}", pin.PublicationId);
        return pin;
    }

    /// <summary>
    /// The scheduler's decision for this tick: <see cref="PublishGate.Held"/> while a valid pin holds the current
    /// generation; <see cref="PublishGate.PublishNow"/> when the live generation is missing on disk or a pin was just
    /// released because the pinned generation became ineligible; otherwise <see cref="PublishGate.Open"/>.
    /// </summary>
    public async Task<PublishGate> CheckGateAsync(CancellationToken ct)
    {
        var current = await publications.GetCurrentAsync(ct);
        if (control is not null && await control.GetPinAsync(ct) is { } pin)
        {
            var (release, rebuild) = await PinReleaseReasonAsync(pin, current, ct);
            if (release is null) return PublishGate.Held;
            await ReleasePinAsync(pin, release, rebuild);
            if (rebuild) return PublishGate.PublishNow;
        }

        // Nothing has ever been published (a fresh install with an empty catalog never turns dirty): publish once, so
        // /repo.json and the other editions answer with a valid empty repository instead of 503.
        if (current is null && store.CurrentGeneration() is null)
        {
            log.LogInformation("No publication exists yet; queuing the first one");
            return PublishGate.PublishNow;
        }

        if (current is not null && store.CurrentGeneration() != current.Generation)
        {
            log.LogWarning("The current generation {Generation} is not live on disk; queuing a publication", current.Generation);
            return PublishGate.PublishNow;
        }

        return PublishGate.Open;
    }

    /// <summary>Why <paramref name="pin"/> no longer holds (null while it does), and whether the catalog must be rebuilt
    /// because of it.</summary>
    private async Task<(string? Reason, bool Rebuild)> PinReleaseReasonAsync(PublicationPin pin, PublicationRecord? current, CancellationToken ct)
    {
        if (current is null || current.Id != pin.PublicationId)
            return ($"publication {pin.PublicationId} is no longer the current one", false);
        if (store.CurrentGeneration() != current.Generation)
            return ($"generation {current.Generation} is not live on disk", true);
        return await control!.RevokedSinceAsync(current, ct) is { } revoked ? (revoked, true) : (null, false);
    }

    private async Task ReleasePinAsync(PublicationPin pin, string reason, bool rebuild)
    {
        if (!await control!.ClearPinAsync(pin.PublicationId, CancellationToken.None)) return;
        log.LogWarning("Released the rollback pin on publication {PublicationId}: {Reason}", pin.PublicationId, reason);
        if (rebuild) await state.MarkDirtyAsync(clock.GetUtcNow(), CancellationToken.None);
    }

    // ------------------------------------------------------------------ files

    private static void WriteSourcesFile(IPublicationStaging staging, CatalogSnapshot snapshot, List<PublicationFileRecord> files)
    {
        var validator = new ExportDocumentValidator(ExportDocumentShape.SourcesFile);
        var (size, sha) = staging.WriteFile(SourcesFile, s =>
        {
            using var checkedOutput = new ValidatingStream(s, validator);
            using var w = new Utf8JsonWriter(checkedOutput, Exporters.ExportJson.WriterOptions);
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
                Exporters.ExportJson.FlushIfLarge(w);
            }

            w.WriteEndArray();
            w.WriteEndObject();
        });
        validator.Complete(snapshot.Sources.Count, SourcesFile);
        files.Add(new PublicationFileRecord(SourcesFile, SourcesFormat, "all", size, sha, snapshot.Sources.Count));
    }

    /// <summary>Path of the source list in every generation. It lists the sources that were publishable when the
    /// generation was built, which is what a rollback eligibility check compares with the sources' state now.</summary>
    public const string SourcesFile = "sources.json";

    private const string SourcesFormat = "sources";

    /// <summary>Adapter version recorded in manifest.json for <c>sources.json</c>.</summary>
    public const string SourcesAdapterVersion = "sources-export/1";

    /// <summary>The adapter version (spec §11 "explicit adapter versions") of the writer of a file of the given format:
    /// the exporter's <see cref="ICatalogExporter.AdapterVersion"/>, or <see cref="SourcesAdapterVersion"/>.</summary>
    private string? AdapterVersionOf(string format) =>
        format == SourcesFormat ? SourcesAdapterVersion : _exporters.TryGetValue(format, out var e) ? e.AdapterVersion : null;

    private static void WriteManifest(IPublicationStaging staging, CatalogSnapshot snapshot, string generation, List<PublicationFileRecord> files,
        Func<string, string?> adapterVersion, out string manifestHash)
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
                if (adapterVersion(f.Format) is { } av) w.WriteString("adapterVersion", av);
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
