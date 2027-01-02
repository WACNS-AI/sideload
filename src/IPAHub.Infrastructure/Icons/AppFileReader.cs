using System.Text.Json;
using Dapper;
using IPAHub.Application.Icons;
using IPAHub.Application.Ports;
using IPAHub.Application.Publication;
using IPAHub.Application.Sources;
using IPAHub.Application.Sources.Releases;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace IPAHub.Infrastructure.Icons;

/// <summary>
/// Opens the app files of a project with a few range requests each (<see cref="RemoteFileStream"/>), records every file in
/// <c>SourceAppFiles</c>, and lets <see cref="AppFileSorting"/> decide which app each belongs to (ADR 0017). A file is opened
/// once; at most <see cref="MaxOpened"/> per call, the rest at the next fetches. An app that is not the source's own is
/// listed only after the checks in <see cref="CheckAsync"/>; one that fails them waits for an administrator
/// (<c>SourceApps</c>), and one that cannot be checked is not listed.
/// </summary>
public sealed class AppFileReader(Db db, ISafeFetcher fetcher, AppIconFiles icons, IOptions<PublicationOptions> publication, TimeProvider clock,
    ILogger<AppFileReader> log) : IAppFileReader
{
    public const int MaxOpened = 12;
    public const int MaxAttempts = 5;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan FileDeadline = TimeSpan.FromSeconds(90);
    /// <summary>No further file is opened after this long, so one slow project does not hold a worker.</summary>
    private static readonly TimeSpan OpeningBudget = TimeSpan.FromMinutes(3);

    private sealed class Row
    {
        public string FileKey { get; set; } = "";
        public string Url { get; set; } = "";
        public string? BundleId { get; set; }
        public string? AppKey { get; set; }
        public string? AppName { get; set; }
        public string? AppVersion { get; set; }
        public string? IconHash { get; set; }
        public string? Doubt { get; set; }
        public DateTime? PublishedAt { get; set; }
        public int Attempts { get; set; }
        public bool ReadDone { get; set; }
        public string State { get; set; } = "";
        public string? Reason { get; set; }
        public bool InList { get; set; }

        public AppFileFacts Facts => new(ReadDone, BundleId, AppName, Doubt);
    }

    private sealed class AppRow
    {
        public string AppKey { get; set; } = "";
        public string Verdict { get; set; } = "";
        public string? Reason { get; set; }
        public int Attempts { get; set; }
        public string? Decision { get; set; }
        public string? DecisionReason { get; set; }
    }

    private sealed class SiblingRow
    {
        public long Id { get; set; }
        public string? SettingsJson { get; set; }
        public string Status { get; set; } = "";
        public string TrustState { get; set; } = "";
        public string RightsState { get; set; } = "";

        public bool Approved => PublicationPolicy.SourceMeetsRightsRule(EnumText.Parse<SourceStatus>(Status), EnumText.Parse<TrustState>(TrustState),
            EnumText.Parse<RightsState>(RightsState));
    }

    public async Task<AppFilesResult> ReadAsync(SourceRecord source, AdapterContext context, IReadOnlyList<AppFile> files, CancellationToken ct)
    {
        var own = BundleIdentifier.Canonical(context.BundleId!);
        var pattern = context.AssetPattern;
        Dictionary<string, Row> rows;
        Dictionary<string, AppRow> apps;
        List<SiblingRow> siblings;
        await using (var c = await db.OpenAsync(ct))
        {
            rows = (await c.QueryAsync<Row>(new CommandDefinition("""
                SELECT FileKey, Url, BundleId, AppKey, AppName, AppVersion, IconHash, Doubt, PublishedAt, Attempts, ReadDone, State, Reason, InList
                FROM SourceAppFiles WHERE SourceId = @Id
                """, new { source.Id }, cancellationToken: ct))).ToDictionary(r => r.FileKey, StringComparer.Ordinal);
            apps = (await c.QueryAsync<AppRow>(new CommandDefinition(
                "SELECT AppKey, Verdict, Reason, Attempts, Decision, DecisionReason FROM SourceApps WHERE SourceId = @Id",
                new { source.Id }, cancellationToken: ct))).ToDictionary(r => r.AppKey, StringComparer.Ordinal);
            siblings = ProjectPrefix(source.CanonicalUrl) is not { } project ? [] : (await c.QueryAsync<SiblingRow>(new CommandDefinition("""
                SELECT Id, SettingsJson, Status, TrustState, RightsState FROM Sources
                WHERE CanonicalUrl LIKE @prefix AND Id <> @Id AND Status <> 'Retired' ORDER BY Id
                """, new { prefix = Like(project + "/releases") + "%", source.Id }, cancellationToken: ct))).ToList();
        }

        var listedBefore = rows.Values.Where(r => r.State == nameof(AppFileState.Listed) && r.BundleId is not null)
            .Select(r => BundleIdentifier.Canonical(r.BundleId!)).ToHashSet(StringComparer.Ordinal);
        AppFileFacts Facts(AppFile f) => rows.GetValueOrDefault(f.Key)?.Facts ?? AppFileFacts.Unknown;

        // Opening a file can prove names wrong, which adds files to open: ask again until nothing is left or the budget is.
        var started = clock.GetTimestamp();
        var tried = new HashSet<string>(StringComparer.Ordinal);
        while (tried.Count < MaxOpened && clock.GetElapsedTime(started) < OpeningBudget
               && AppFileSorting.ToOpen(files, Facts, own).FirstOrDefault(f => !tried.Contains(f.Key)) is { } next)
        {
            tried.Add(next.Key);
            rows[next.Key] = await OpenAsync(source.Id, next, rows.GetValueOrDefault(next.Key), ct);
            // At once: a stop in between must not cost the work done.
            await using var c = await db.OpenAsync(ct);
            await SaveAsync(c, source.Id, next, rows[next.Key], ct);
        }

        var verdicts = new Dictionary<string, AppVerdict>(StringComparer.Ordinal);
        foreach (var group in files.Where(f => Facts(f).BundleId is not null).GroupBy(f => BundleIdentifier.Canonical(Facts(f).BundleId!)).Where(g => g.Key != own))
            verdicts[group.Key] = await VerdictAsync(source, own, group.Key, group.Select(f => Facts(f).AppName).ToList(), apps.GetValueOrDefault(group.Key),
                siblings, listedBefore.Contains(group.Key), ct);

        var sorted = AppFileSorting.Sort(files, Facts, (context.BundleId!, context.Name ?? context.SourceName!), pattern,
            key => verdicts.TryGetValue(key, out var verdict) ? verdict : Decided(apps.GetValueOrDefault(key)));
        await WithdrawAsync(source.Id, sorted, rows, verdicts, ct);
        await RecordAsync(source.Id, sorted, rows, ct);

        var listed = sorted.Where(s => s.App is not null).ToList();
        var shown = listed.Select(s => BundleIdentifier.Canonical(s.App!.BundleId)).ToHashSet(StringComparer.Ordinal);
        // An app that was turned down or that another source took over is not missing.
        var missing = !shown.Contains(own) || listedBefore.Any(b => b != own && !shown.Contains(b) && !verdicts.ContainsKey(b)
            && apps.GetValueOrDefault(b)?.Decision != nameof(AppFileState.Rejected));
        return new AppFilesResult(
            listed.ToDictionary(s => s.File.Key, s => s.App! with { IconUrl = IconOf(s, rows) }, StringComparer.Ordinal),
            sorted.Any(s => s.State == AppFileState.Waiting) || AppFileSorting.ToOpen(files, Facts, own).Count > 0, missing);
    }

    /// <summary>An edition under the own app's ID needs no check, but an administrator can decide on it.</summary>
    private static AppVerdict Decided(AppRow? app) => app?.Decision switch
    {
        nameof(AppFileState.Rejected) => new AppVerdict(AppFileState.Rejected, app.DecisionReason),
        nameof(AppFileState.Listed) => new AppVerdict(AppFileState.Listed, Approved: true),
        _ => new AppVerdict(AppFileState.Listed),
    };

    /// <summary>The icon in the file, else the one in the newest other file of the same app that has one.</summary>
    private string? IconOf(SortedFile file, Dictionary<string, Row> rows)
    {
        var row = rows.GetValueOrDefault(file.File.Key);
        var hash = row?.IconHash ?? rows.Values
            .Where(r => r.IconHash is not null && string.Equals(r.BundleId, file.App!.BundleId, StringComparison.OrdinalIgnoreCase)
                && (row?.AppName is null || r.AppName == row.AppName))
            .MaxBy(r => r.PublishedAt ?? DateTime.MinValue)?.IconHash;
        return hash is not null && icons.Find(hash) is not null ? $"{publication.Value.BaseUrl.TrimEnd('/')}/icons/{hash}.png" : null;
    }

    // ------------------------------------------------------------------ files

    private async Task<Row> OpenAsync(long sourceId, AppFile file, Row? before, CancellationToken ct)
    {
        var row = new Row { FileKey = file.Key, Url = file.Url, PublishedAt = file.PublishedAt?.UtcDateTime, Attempts = (before?.Attempts ?? 0) + 1, InList = true,
            State = before?.State ?? nameof(AppFileState.Waiting) };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(FileDeadline);
        try
        {
            await using var stream = await RemoteFileStream.OpenAsync(fetcher, file.Url, RequestDeadline, deadline.Token);
            var details = await IpaDetails.ReadAsync(stream, deadline.Token);
            row.BundleId = details.BundleId;
            row.AppName = TextNormalizer.Clean(details.Name, 200) ?? details.BundleId;
            row.AppVersion = details.Version;
            row.Doubt = details.Doubt;
            row.IconHash = details.IconPng is { } png ? await icons.SaveAsync(png, ct) : null;
            row.ReadDone = true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            Failed("Reading the file took too long.", permanent: false);
        }
        catch (RemoteFileException ex)
        {
            Failed(ex.Message, ex.Permanent);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The file is untrusted: whatever a damaged one makes the zip or list reader throw, it stays damaged.
            log.LogInformation(ex, "Source {SourceId}: {Url} is not a readable app file", sourceId, UrlCanonicalizer.Redact(file.Url));
            Failed("Not a readable app file.", permanent: true);
        }

        return row;

        void Failed(string why, bool permanent)
        {
            row.ReadDone = permanent || row.Attempts >= MaxAttempts;
            // On a file without an app ID this is the reason it is unreadable, not a doubt about an app.
            row.Doubt = why;
            if (before?.BundleId is null) return;
            // Opened before and now again for a new check: what it said then still holds.
            (row.BundleId, row.AppName, row.AppVersion, row.IconHash, row.Doubt) = (before.BundleId, before.AppName, before.AppVersion, before.IconHash, before.Doubt);
        }
    }

    private Task SaveAsync(MySqlConnection c, long sourceId, AppFile f, Row r, CancellationToken ct) => c.ExecuteAsync(new CommandDefinition("""
        INSERT INTO SourceAppFiles (SourceId, FileKey, FileName, Url, ReleaseTag, SizeBytes, PublishedAt, BundleId, AppKey, AppName, AppVersion, IconHash, Doubt,
          Attempts, ReadDone, State, Reason, InList, FirstSeenAt, UpdatedAt)
        VALUES (@sourceId, @Key, @Name, @Url, @Tag, @Size, @published, @BundleId, @AppKey, @AppName, @AppVersion, @IconHash, @Doubt,
          @Attempts, @ReadDone, @State, @Reason, 1, @now, @now)
        ON DUPLICATE KEY UPDATE BundleId = @BundleId, AppKey = @AppKey, AppName = @AppName, AppVersion = @AppVersion, IconHash = @IconHash, Doubt = @Doubt,
          Attempts = @Attempts, ReadDone = @ReadDone, State = @State, Reason = @Reason, InList = 1, UpdatedAt = @now
        """, new
    {
        sourceId,
        f.Key,
        f.Name,
        f.Url,
        f.Tag,
        f.Size,
        published = f.PublishedAt?.UtcDateTime,
        r.BundleId,
        r.AppKey,
        r.AppName,
        r.AppVersion,
        r.IconHash,
        Doubt = Cap(r.Doubt, 300),
        r.Attempts,
        r.ReadDone,
        r.State,
        Reason = Cap(r.Reason, 500),
        now = clock.GetUtcNow().UtcDateTime,
    }, cancellationToken: ct));

    /// <summary>A listed file that is now held or turned down, or an Apple TV build that gives way to the iPhone build, is withdrawn at once. Just leaving it out would keep it public for the
    /// days a removed listing stays. Before the new states are recorded, so a stop in between repeats it.</summary>
    private async Task WithdrawAsync(long sourceId, IReadOnlyList<SortedFile> sorted, Dictionary<string, Row> rows, Dictionary<string, AppVerdict> verdicts,
        CancellationToken ct)
    {
        static bool Held(AppFileState? state) => state is AppFileState.Quarantined or AppFileState.Rejected;
        var now = sorted.ToDictionary(s => s.File.Key, s => s.State, StringComparer.Ordinal);
        var urls = rows.Values.Where(r => r.State == nameof(AppFileState.Listed)
                && (now.TryGetValue(r.FileKey, out var state) ? Held(state) || (state == AppFileState.SameApp && AppDoubts.IsOtherDevice(r.Doubt)) : r.AppKey is not null && Held(verdicts.GetValueOrDefault(r.AppKey)?.Verdict)))
            .Select(r => r.Url).ToList();
        if (urls.Count > 0)
            await db.InTransactionAsync(async (c, tx) => await WithdrawAsync(c, tx, sourceId, urls, clock.GetUtcNow().UtcDateTime, ct), ct);
    }

    /// <summary>Retires the source's links to these files: they are not published until the source lists them again.</summary>
    internal static async Task<int> WithdrawAsync(MySqlConnection c, MySqlTransaction tx, long sourceId, IReadOnlyList<string> urls, DateTime now, CancellationToken ct)
    {
        if (urls.Count == 0) return 0;
        var withdrawn = await c.ExecuteAsync(new CommandDefinition(
            "UPDATE DownloadLinks SET RetiredAt = @now WHERE SourceId = @sourceId AND Url IN @urls AND RetiredAt IS NULL",
            new { sourceId, urls, now }, tx, cancellationToken: ct));
        if (withdrawn > 0) await CatalogWriter.BumpRevisionAsync(c, tx, now, ct);
        return withdrawn;
    }

    /// <summary>Writes only what changed: most fetches find the files of the last one.</summary>
    private async Task RecordAsync(long sourceId, IReadOnlyList<SortedFile> sorted, Dictionary<string, Row> rows, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        foreach (var s in sorted)
        {
            var row = rows.GetValueOrDefault(s.File.Key);
            var state = s.State.ToString();
            if (row is not null && row.State == state && row.Reason == Cap(s.Reason, 500) && row.AppKey == s.AppKey && row.InList) continue;
            row ??= rows[s.File.Key] = new Row { FileKey = s.File.Key, Url = s.File.Url, PublishedAt = s.File.PublishedAt?.UtcDateTime };
            (row.State, row.Reason, row.AppKey, row.InList) = (state, s.Reason, s.AppKey, true);
            await SaveAsync(c, sourceId, s.File, row, ct);
        }

        var current = sorted.Select(s => s.File.Key).ToHashSet(StringComparer.Ordinal);
        var gone = rows.Values.Where(r => r.InList && !current.Contains(r.FileKey)).Select(r => r.FileKey).ToList();
        if (gone.Count > 0)
            await c.ExecuteAsync(new CommandDefinition("UPDATE SourceAppFiles SET InList = 0, UpdatedAt = @now WHERE SourceId = @sourceId AND FileKey IN @gone",
                new { sourceId, gone, now = clock.GetUtcNow().UtcDateTime }, cancellationToken: ct));
    }

    // ------------------------------------------------------------------ apps other than the source's own

    private async Task<AppVerdict> VerdictAsync(SourceRecord source, string own, string bundle, IReadOnlyList<string?> names, AppRow? known,
        IReadOnlyList<SiblingRow> siblings, bool listedBefore, CancellationToken ct)
    {
        if (known?.Decision == nameof(AppFileState.Rejected)) return new AppVerdict(AppFileState.Rejected, known.DecisionReason);
        foreach (var s in siblings)
        {
            var settings = AdapterContext.FromSettings(s.SettingsJson);
            if (settings.BundleId is not { } theirs || BundleIdentifier.Canonical(theirs) != bundle) continue;
            if (s.Approved) return new AppVerdict(AppFileState.OtherSource, $"Source {s.Id} of the same project lists this app.");
            if (known?.Decision != nameof(AppFileState.Listed))
                return new AppVerdict(AppFileState.Quarantined, $"Source {s.Id} of the same project holds this app and is not approved.");
        }

        var approved = siblings.Where(s => s.Approved).Select(s => s.Id).ToList();
        if (approved.Count > 0 && !listedBefore)
        {
            await using var c = await db.OpenAsync(ct);
            if (await c.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT SourceId FROM SourceAppFiles WHERE SourceId IN @approved AND BundleId = @bundle AND State = 'Listed' AND InList = 1 ORDER BY SourceId LIMIT 1",
                    new { approved, bundle }, cancellationToken: ct)) is { } other)
                return new AppVerdict(AppFileState.OtherSource, $"Source {other} of the same project lists this app.");
        }

        if (known?.Decision == nameof(AppFileState.Listed)) return new AppVerdict(AppFileState.Listed, Approved: true);
        // The name can change with any release, so it is looked at every time; the rest is asked once per app.
        if (names.Select(AppDoubts.InName).FirstOrDefault(d => d is not null) is { } name) return await KeepAsync(AppFileState.Quarantined, name);
        if (known is not null && known.Verdict != nameof(AppFileState.Waiting)) return new AppVerdict(EnumText.Parse<AppFileState>(known.Verdict), known.Reason);
        var (state, reason) = await CheckAsync(source, own, bundle, siblings, ct);
        if (state == AppFileState.Waiting && (known?.Attempts ?? 0) + 1 >= MaxAttempts)
            (state, reason) = (AppFileState.Quarantined, "The App Store could not be asked whether this is someone else's app.");
        return await KeepAsync(state, reason);

        async Task<AppVerdict> KeepAsync(AppFileState verdict, string? why)
        {
            await using var c = await db.OpenAsync(ct);
            await c.ExecuteAsync(new CommandDefinition("""
                INSERT INTO SourceApps (SourceId, AppKey, Verdict, Reason, Attempts, CheckedAt) VALUES (@Id, @bundle, @verdict, @why, 1, @now)
                ON DUPLICATE KEY UPDATE Verdict = @verdict, Reason = @why, Attempts = Attempts + 1, CheckedAt = @now
                """, new { source.Id, bundle, verdict = verdict.ToString(), why = Cap(why, 500), now = clock.GetUtcNow().UtcDateTime }, cancellationToken: ct));
            return new AppVerdict(verdict, why);
        }
    }

    /// <summary>Whether an app that turned up in a project may be the work of someone else: another project's app in the
    /// catalog, or an App Store app of another developer. An app ID with the developer's own prefix needs no check.</summary>
    private async Task<(AppFileState, string?)> CheckAsync(SourceRecord source, string own, string bundle, IReadOnlyList<SiblingRow> siblings, CancellationToken ct)
    {
        if (AppDoubts.SameDeveloper(own, bundle)) return (AppFileState.Listed, null);
        await using (var c = await db.OpenAsync(ct))
        {
            // Links to files of the same owner's projects say nothing against it. One other link is enough: a list that points to
            // a copy must not make the copy the app's project.
            var links = (await c.QueryAsync<(long SourceId, string Url)>(new CommandDefinition("""
                SELECT l.SourceId, l.Url
                FROM Applications a
                JOIN Variants v ON v.ApplicationId = a.Id
                JOIN Versions ver ON ver.VariantId = v.Id
                JOIN DownloadLinks l ON l.VersionId = ver.Id
                WHERE a.CanonicalBundleId = @bundle AND l.SourceId NOT IN @project
                LIMIT 500
                """, new { bundle, project = siblings.Select(s => s.Id).Append(source.Id).ToList() }, cancellationToken: ct))).ToList();
            var owner = OwnerFiles(source.CanonicalUrl);
            var elsewhere = links.Where(l => owner is null || !l.Url.Contains(owner, StringComparison.OrdinalIgnoreCase)).ToList();
            if (elsewhere.Count > 0)
                return (AppFileState.Quarantined, $"Source {elsewhere[0].SourceId} already lists an app with this ID from another place.");
        }

        var answer = await fetcher.GetAsync(new FetchRequest($"https://itunes.apple.com/lookup?bundleId={Uri.EscapeDataString(bundle)}", null, null,
            1024 * 1024, 4 * 1024 * 1024, RequestDeadline), ct);
        if (answer.Status != FetchStatus.Ok || answer.Body is null) return (AppFileState.Waiting, "The App Store has not been asked about this app yet.");
        try
        {
            using var doc = JsonDocument.Parse(answer.Body);
            var results = JsonRead.Array(doc.RootElement, "results").ToList();
            if (JsonRead.Prop(doc.RootElement, "resultCount") is null) return (AppFileState.Waiting, "The App Store gave no usable answer.");
            return results.Count == 0 ? (AppFileState.Listed, null)
                : (AppFileState.Quarantined, $"The App Store has an app with this ID: {JsonRead.Str(results[0], 100, "trackName")} by {JsonRead.Str(results[0], 100, "sellerName")}.");
        }
        catch (JsonException)
        {
            return (AppFileState.Waiting, "The App Store gave no usable answer.");
        }
    }

    /// <summary><c>https://api.github.com/repos/o/r</c>: what the addresses of all sources of a project begin with.</summary>
    internal static string? ProjectPrefix(string url) => url.LastIndexOf("/releases", StringComparison.OrdinalIgnoreCase) is > 0 and var at ? url[..at] : null;

    /// <summary>What the addresses of the files of a GitHub project's owner contain, also behind a download proxy.</summary>
    internal static string? OwnerFiles(string url)
    {
        const string api = "https://api.github.com/repos/";
        return ProjectPrefix(url) is { } p && p.StartsWith(api, StringComparison.OrdinalIgnoreCase) ? $"https://github.com/{p[api.Length..].Split('/')[0]}/" : null;
    }

    private static string Like(string text) => text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
        .Replace("_", "\\_", StringComparison.Ordinal);

    private static string? Cap(string? s, int max) => s is null || s.Length <= max ? s : s[..max];
}
