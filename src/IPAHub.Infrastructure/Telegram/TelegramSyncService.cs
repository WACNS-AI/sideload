using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Dapper;
using IPAHub.Application.Icons;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Admin;
using IPAHub.Infrastructure.Icons;
using IPAHub.Infrastructure.Persistence;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Telegram;

/// <summary>
/// Keeps the Telegram sources up to date (ADR 0016). One run at a time (job key <see cref="JobKey"/>): delete the copies that
/// may no longer be offered, look at the channels that are due, read what each new app file says about itself, copy the files
/// of approved sources to where their channel's <see cref="TelegramStorageModes"/> says, and ask for a fetch of every source that changed. Problems are recorded per channel and file; the run
/// itself does not fail on them.
/// </summary>
public sealed partial class TelegramSyncService(Db db, TelegramStore store, TelegramConnection connection, IntegrationSecretStore secrets, IFileStorage cloudStorage, TelegramPace pace, AppIconFiles icons, ISafeFetcher fetcher, IOptionsMonitor<TelegramOptions> options, TimeProvider clock, ILogger<TelegramSyncService> log)
{
    public const string JobKey = "telegram-sync";
    public const int MaxAttempts = 5;
    private const int PagesPerScan = 20;
    private const int ReadsPerRun = 100;
    private static readonly TimeSpan Budget = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan CopyReserve = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RecheckEvery = TimeSpan.FromHours(1);

    public const string ChannelChanged = "channel_changed";
    /// <summary>Errors of a channel that trying again does not fix.</summary>
    public static readonly IReadOnlySet<string> PermanentErrors = new HashSet<string> { "channel_not_found", "channel_private", "not_a_channel", ChannelChanged };

    /// <summary>A private channel the account is no member of. Not permanent: it can join (again), and until then what is stored stays listed.</summary>
    public const string NotJoined = "channel_not_joined";
    public const string NotJoinedMessage = "The Telegram account is not a member of this private channel. Join it with that account to get updates. Files already stored stay.";

    [GeneratedRegex(@"[^A-Za-z0-9._-]+")]
    private static partial Regex Unsafe();

    /// <summary>True when a run would find something to do: a channel, or a copy whose source is gone.</summary>
    public async Task<bool> HasWorkAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM Sources WHERE Format = 'Telegram') OR EXISTS (SELECT 1 FROM TelegramFiles WHERE StorageMessageId IS NOT NULL OR CloudState <> 'None')", cancellationToken: ct));
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var changed = new HashSet<long>();
        try
        {
            // A withdrawn file is no longer offered from the moment it is withdrawn (TelegramDownloads). Its copy in Cloudflare
            // goes at once, the one in Telegram when Telegram can be reached.
            var gone = await RetireAsync(changed, ct);

            var channels = await store.ChannelsAsync(ct);
            await store.LoadPaceAsync(pace, ct);
            var due = channels.Where(c => pace.MayRead(options.CurrentValue, newPosts: true) && c.MayScan && (c.TriedAt is null || Now() - c.TriedAt >= TimeSpan.FromMinutes(Math.Max(1, options.CurrentValue.ScanMinutes)))).ToList();
            if (due.Count == 0 && gone.Count == 0 && (await ToReadAsync(channels, ct)).Count == 0 && (!pace.MayCopy(options.CurrentValue) || (await ToCopyAsync(channels, ct)).Count == 0)) return;

            TelegramConnection.Lease lease;
            try
            {
                lease = await connection.UseAsync(ct);
            }
            catch (TelegramException)
            {
                // No account, or a pause: the admin page says which.
                return;
            }

            await using (lease)
            {
                try
                {
                    await DeleteAsync(lease, gone, ct);
                    var known = new Dictionary<long, TelegramChannelInfo>();
                    // Discovery and metadata reads must hand over to copying even when there is a large backlog.
                    var readBudget = pace.MayCopy(options.CurrentValue) && channels.Any(c => c.MayCopy)
                        ? Budget - CopyReserve : Budget;
                    foreach (var channel in due.OrderBy(c => c.TriedAt ?? DateTime.MinValue))
                    {
                        if (watch.Elapsed >= readBudget || !pace.MayRead(options.CurrentValue, newPosts: true)) break;
                        await ScanAsync(lease.Reader, channel, known, changed, watch, readBudget, ct);
                    }

                    // A channel that just failed is left alone until its next look.
                    channels = await store.ChannelsAsync(ct);
                    foreach (var file in await ToReadAsync(channels, ct))
                    {
                        if (watch.Elapsed >= readBudget) break;
                        if (file.LinkUrl is null && !pace.MayRead(options.CurrentValue)) continue;
                        await ReadAsync(lease.Reader, channels.First(c => c.SourceId == file.SourceId), file, known, changed, ct);
                    }

                    if (pace.MayCopy(options.CurrentValue)) await CopyAsync(lease, known, changed, watch, ct);
                    // What was just copied can have replaced an older version.
                    await DeleteAsync(lease, await RetireAsync(changed, ct), ct);
                }
                catch (TelegramException ex)
                {
                    // Only what concerns the account or the connection gets here.
                    if (ex.RetryAfter is not null)
                    {
                        pace.Waited(options.CurrentValue);
                        await store.SavePaceAsync(pace, clock.GetUtcNow(), CancellationToken.None);
                    }

                    await lease.ReportAsync(ex);
                }
            }
        }
        finally
        {
            await FetchAsync(changed);
        }
    }

    /// <summary>One paced step: its end is told to <see cref="TelegramPace"/>, with how often Telegram asked for a short wait in it.</summary>
    private PacedStep Step(ITelegramReader reader, bool copy = false) => new(this, reader, reader.Waits, copy);

    private readonly struct PacedStep(TelegramSyncService sync, ITelegramReader reader, int waits, bool copy) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => new(sync.StepDoneAsync(reader.Waits - waits, copy));
    }

    private Task StepDoneAsync(int waits, bool copy)
    {
        pace.Done(options.CurrentValue, waits, copy);
        return store.SavePaceAsync(pace, clock.GetUtcNow(), CancellationToken.None);
    }

    private async Task<T> PacedAsync<T>(ITelegramReader reader, Func<Task<T>> call, CancellationToken ct)
    {
        await pace.NextAsync(options.CurrentValue, ct);
        await using var step = Step(reader);
        return await call();
    }

    // ------------------------------------------------------------------ channels

    private async Task<TelegramChannelInfo> ResolveAsync(ITelegramReader reader, TelegramChannelRow channel, Dictionary<long, TelegramChannelInfo> known, CancellationToken ct)
    {
        if (known.TryGetValue(channel.SourceId, out var info)) return info;
        if (TelegramChannelUrl.TryParsePrivate(channel.CanonicalUrl, out _, out var privateId))
        {
            if ((await connection.StorageAsync(ct))?.ChannelId == privateId)
                throw new TelegramException("not_a_channel", "This is the channel Sideload keeps its files in.", permanent: true);
            try
            {
                return known[channel.SourceId] = await reader.ResolveJoinedAsync(privateId, ct);
            }
            catch (TelegramException ex) when (ex.Code == "channel_private")
            {
                throw new TelegramException(NotJoined, NotJoinedMessage);
            }
        }

        if (!TelegramChannelUrl.TryParse(channel.CanonicalUrl, out _, out var name))
            throw new TelegramException("channel_not_found", "The source's address is not a Telegram channel.", permanent: true);
        info = await reader.ResolveAsync(name, ct);
        // An approval is for a channel, not for its name: names can be given up and taken by someone else.
        if (channel.ChannelId is { } id && id != info.Id)
            throw new TelegramException(ChannelChanged, "The name now belongs to another channel. Add it as a new source if you trust it.", permanent: true);
        return known[channel.SourceId] = info;
    }

    private async Task ScanAsync(ITelegramReader reader, TelegramChannelRow channel, Dictionary<long, TelegramChannelInfo> known, HashSet<long> changed, Stopwatch watch, TimeSpan readBudget, CancellationToken ct)
    {
        await SaveChannelAsync("INSERT INTO TelegramChannels (SourceId, TriedAt) VALUES (@SourceId, @now) ON DUPLICATE KEY UPDATE TriedAt = @now",
            new { channel.SourceId, now = Now() }, ct);
        try
        {
            var info = await ResolveAsync(reader, channel, known, ct);
            var any = false;

            // New posts, back to the newest known one. The first look takes one page and leaves the rest to the backlog below.
            // The place is kept after every page, so that a wait or a limit does not make the next look start over.
            var first = channel.NewestId == 0;
            for (var more = true; more;)
            {
                var goesOn = channel.NewBefore > 0;
                more = false;
                while (true)
                {
                    var page = await PacedAsync(reader, () => reader.HistoryAsync(info, channel.NewBefore, channel.NewestId, ct), ct);
                    foreach (var post in page) any |= await SavePostAsync(channel.SourceId, post, recheck: false, ct);
                    if (page.Count > 0) (channel.NewBefore, channel.NewTop) = (page.Min(p => p.Id), Math.Max(channel.NewTop, page.Max(p => p.Id)));
                    if (first) (channel.OldestId, channel.Complete) = (channel.NewBefore, page.Count == 0);
                    if (first || page.Count == 0)
                    {
                        (channel.NewestId, channel.NewBefore, channel.NewTop) = (Math.Max(channel.NewestId, channel.NewTop), 0, 0);
                        // What an earlier look left over is read; since then there can be newer posts.
                        more = goesOn;
                        break;
                    }

                    await KeepPlaceAsync();
                    if (watch.Elapsed >= readBudget || !pace.MayRead(options.CurrentValue, newPosts: true)) break;
                }

                more &= watch.Elapsed < readBudget && pace.MayRead(options.CurrentValue, newPosts: true);
            }

            await KeepPlaceAsync();
            for (var i = 0; i < PagesPerScan && !channel.Complete && watch.Elapsed < readBudget && pace.MayRead(options.CurrentValue); i++)
            {
                var page = await PacedAsync(reader, () => reader.HistoryAsync(info, channel.OldestId, 0, ct), ct);
                foreach (var post in page) any |= await SavePostAsync(channel.SourceId, post, recheck: false, ct);
                if (page.Count == 0) channel.Complete = true;
                else channel.OldestId = page.Min(p => p.Id);
                await KeepPlaceAsync();
            }

            // The posts not read yet come first. What the first look found needs no second look yet.
            if (channel.Complete && channel.ScannedAt is null) await RecheckedAsync(channel.SourceId, ct);
            else if (channel.Complete && (channel.RecheckedId > 0 || channel.RecheckedAt is null || Now() - channel.RecheckedAt >= RecheckEvery))
                any |= await RecheckAsync(reader, info, channel, changed, watch, readBudget, ct);

            if (any) changed.Add(channel.SourceId);

            async Task KeepPlaceAsync()
            {
                await SaveChannelAsync("""
                    UPDATE TelegramChannels SET ChannelId = @id, Title = @title, About = @about, NewestId = @NewestId, OldestId = @OldestId, NewBefore = @NewBefore, NewTop = @NewTop, Complete = @Complete,
                      ScannedAt = @now, ErrorCode = NULL, ErrorMessage = NULL WHERE SourceId = @SourceId
                    """, new
                {
                    channel.SourceId, id = info.Id, title = Cap(info.Title, 200), about = Cap(info.About, 1000), channel.NewestId, channel.OldestId, channel.NewBefore, channel.NewTop, channel.Complete, now = Now(),
                }, ct);
                if (any || channel.ScannedAt is null || channel.ErrorCode is not null) changed.Add(channel.SourceId);
            }
        }
        catch (TelegramException ex) when (ex.RetryAfter is not null)
        {
            // Not the channel's problem. It is due again when the wait is over, behind the channels that have waited longer.
            await SaveChannelAsync("UPDATE TelegramChannels SET TriedAt = @due, ErrorCode = NULL, ErrorMessage = NULL WHERE SourceId = @SourceId",
                new { channel.SourceId, due = Now() - TimeSpan.FromMinutes(Math.Max(1, options.CurrentValue.ScanMinutes)) }, ct);
            throw;
        }
        catch (TelegramException ex)
        {
            // Telegram's answer to an account that was removed from a private channel or left it.
            var (code, message) = ex.Code == "channel_private" && TelegramChannelUrl.TryParsePrivate(channel.CanonicalUrl, out _, out _) ? (NotJoined, NotJoinedMessage) : (ex.Code, ex.Message);
            await SaveChannelAsync("UPDATE TelegramChannels SET ErrorCode = @code, ErrorMessage = @message WHERE SourceId = @SourceId",
                new { code, message = Cap(message, 500), channel.SourceId }, ct);
            if (ex.ConcernsAccount) throw;
        }
    }

    private async Task SaveChannelAsync(string sql, object values, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition(sql, values, cancellationToken: ct));
    }

    /// <summary>Posts can be edited later, and Telegram does not tell, so everything known is looked up again. A file the publisher replaced
    /// goes; one whose post was deleted stays when Sideload has a copy or it is hosted elsewhere. One look does a part of a big channel,
    /// and the next one goes on from there, so that this holds up neither the other channels nor the files.</summary>
    private async Task<bool> RecheckAsync(ITelegramReader reader, TelegramChannelInfo info, TelegramChannelRow channel, HashSet<long> changed, Stopwatch watch, TimeSpan readBudget, CancellationToken ct)
    {
        var any = false;
        var sourceId = channel.SourceId;
        var chunks = Judged([channel], await store.FilesAsync(sourceId, ct)).Where(f => f.RemovedAt is null && f.MessageId > channel.RecheckedId).Select(f => f.MessageId).Distinct().Order().Chunk(100).ToList();
        for (var i = 0; i < chunks.Count; i++)
        {
            if (i == PagesPerScan || watch.Elapsed >= readBudget || !pace.MayRead(options.CurrentValue)) return any;
            var chunk = chunks[i];
            var posts = (await PacedAsync(reader, () => reader.PostsAsync(info, chunk, ct), ct)).ToDictionary(p => p.Id);
            foreach (var id in chunk)
                any |= posts.TryGetValue(id, out var post) ? await SavePostAsync(sourceId, post, recheck: true, ct) : await GoneAsync(sourceId, id, ct);
            if (any) changed.Add(sourceId);
            await SaveChannelAsync("UPDATE TelegramChannels SET RecheckedId = @id WHERE SourceId = @sourceId", new { id = chunk[^1], sourceId }, ct);
        }

        await RecheckedAsync(sourceId, ct);
        return any;
    }

    private Task RecheckedAsync(long sourceId, CancellationToken ct) =>
        SaveChannelAsync("UPDATE TelegramChannels SET RecheckedAt = @now, RecheckedId = 0 WHERE SourceId = @sourceId", new { sourceId, now = Now() }, ct);

    private sealed record Item(string Key, long? FileId, string? Link, string Name, long? Size);

    /// <summary>The app files of a post: an uploaded .ipa, unless the channel protects its content, and direct https links to one.</summary>
    private static List<Item> Items(TelegramPost post)
    {
        var items = new List<Item>();
        if (post.File is { } file && !post.ProtectedContent && file.FileName.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase))
            items.Add(new Item(Hash("file:" + file.FileId.ToString(CultureInfo.InvariantCulture)), file.FileId, null, Cap(file.FileName, 255)!, file.Size));
        foreach (var link in post.Links)
            if (UrlCanonicalizer.TryCanonicalize(link, out var url) && url.Length <= 2048 && new Uri(url).AbsolutePath is var path
                && path.EndsWith(".ipa", StringComparison.OrdinalIgnoreCase) && !TelegramChannelUrl.IsTelegramHost(url))
                items.Add(new Item(Hash("link:" + url), null, url, Cap(Uri.UnescapeDataString(path[(path.LastIndexOf('/') + 1)..]), 255)!, null));
        return items.DistinctBy(i => i.Key).ToList();
    }

    private async Task<bool> SavePostAsync(long sourceId, TelegramPost post, bool recheck, CancellationToken ct)
    {
        // Protection that was switched on later stops new copies, not the ones made before.
        if (recheck && post.ProtectedContent) return false;
        var items = Items(post);
        var any = false;
        if (items.Count > 0)
        {
            await using var c = await db.OpenAsync(ct);
            foreach (var i in items)
                any |= await c.ExecuteAsync(new CommandDefinition("""
                    INSERT INTO TelegramFiles (SourceId, MessageId, ItemKey, TelegramFileId, LinkUrl, FileName, SizeBytes, PostText, PostedAt, CreatedAt)
                    VALUES (@sourceId, @Id, @Key, @FileId, @Link, @Name, @Size, @text, @at, @now)
                    ON DUPLICATE KEY UPDATE PostText = @text, RemovedAt = NULL
                    """, new { sourceId, post.Id, i.Key, i.FileId, i.Link, i.Name, i.Size, text = Cap(post.Text?.Trim(), 4000), at = post.At.UtcDateTime, now = Now() },
                    cancellationToken: ct)) > 1; // 2: the text changed or the post is back. A new file (1) counts once it is read.
        }

        return recheck ? any | await RemoveAsync(sourceId, post.Id, items.Select(i => i.Key).ToArray(), ct) : any;
    }

    /// <summary>The post was deleted: a file that was not copied yet is lost.</summary>
    private async Task<bool> GoneAsync(long sourceId, int messageId, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition(
            "UPDATE TelegramFiles SET RemovedAt = @now WHERE SourceId = @sourceId AND MessageId = @messageId AND RemovedAt IS NULL AND LinkUrl IS NULL AND StorageMessageId IS NULL AND CloudState <> 'Copied'",
            new { sourceId, messageId, now = Now() }, cancellationToken: ct)) > 0;
    }

    private async Task<bool> RemoveAsync(long sourceId, int messageId, string[] except, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await c.ExecuteAsync(new CommandDefinition(
            $"UPDATE TelegramFiles SET RemovedAt = @now WHERE SourceId = @sourceId AND MessageId = @messageId AND RemovedAt IS NULL{(except.Length > 0 ? " AND ItemKey NOT IN @except" : "")}",
            new { sourceId, messageId, except, now = Now() }, cancellationToken: ct)) > 0;
    }

    // ------------------------------------------------------------------ app details

    private async Task<List<TelegramFileRow>> ToReadAsync(IReadOnlyList<TelegramChannelRow> channels, CancellationToken ct)
    {
        var open = channels.Where(c => c.MayScan && !Unavailable(c)).Select(c => c.SourceId).ToHashSet();
        var may = pace.MayRead(options.CurrentValue);
        return Judged(channels, await store.FilesAsync(null, ct))
            .Where(f => (may || f.LinkUrl is not null) && f.RemovedAt is null && f.ReadState == TelegramReadStates.Found && open.Contains(f.SourceId) && (f.RetryAt is null || f.RetryAt <= Now()))
            .Take(ReadsPerRun).ToList();
    }

    /// <summary>Without the older files of channels that wait for approval: the newest are enough to judge one by, and each file costs the
    /// account requests. <paramref name="files"/> are newest first.</summary>
    private IEnumerable<TelegramFileRow> Judged(IReadOnlyList<TelegramChannelRow> channels, IReadOnlyList<TelegramFileRow> files)
    {
        var most = options.CurrentValue.FilesBeforeApproval;
        if (most <= 0) return files;
        var pending = channels.Where(c => c.Status == SourceStatus.PendingApproval).Select(c => c.SourceId).ToHashSet();
        var seen = new Dictionary<long, int>();
        return files.Where(f => !pending.Contains(f.SourceId) || (f.RemovedAt is null && (seen[f.SourceId] = seen.GetValueOrDefault(f.SourceId) + 1) <= most));
    }

    private static bool Unavailable(TelegramChannelRow c) => c.ErrorCode is { } code && (code == NotJoined || PermanentErrors.Contains(code));

    private async Task ReadAsync(ITelegramReader reader, TelegramChannelRow channel, TelegramFileRow file, Dictionary<long, TelegramChannelInfo> known, HashSet<long> changed,
        CancellationToken ct)
    {
        if (file.LinkUrl is null) await pace.NextAsync(options.CurrentValue, ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(ReadLimit);
        try
        {
            await using var step = file.LinkUrl is null ? Step(reader) : (IAsyncDisposable?)null;
            RemoteFileStream stream;
            long? size = file.SizeBytes;
            if (file.LinkUrl is { } url)
            {
                stream = await RemoteFileStream.OpenAsync(fetcher, url, TimeSpan.FromSeconds(20), limit.Token);
                size = stream.Length;
            }
            else
            {
                var (info, post) = await PostAsync(reader, channel, file, known, limit.Token);
                stream = await RemoteFileStream.OpenAsync(async (from, length, token) => (await reader.ReadAsync(info, post, from, length, token), post.File!.Size), limit.Token);
            }

            IpaDetails app;
            await using (stream) app = await IpaDetails.ReadAsync(stream, limit.Token);
            var icon = app.IconPng is null ? null : await icons.SaveAsync(app.IconPng, ct);
            await UpdateFileAsync("""
                ReadState = 'Read', Attempts = 0, RetryAt = NULL, Error = NULL, BundleId = @BundleId, AppName = @Name, Version = @version, Build = @build, MinOS = @min,
                IconHash = @icon, SizeBytes = @size
                """, new { file.Id, app.BundleId, app.Name, version = Cap(app.Version, 100), build = Cap(app.Build, 100), min = Cap(app.MinOS, 32), icon, size }, ct);
            changed.Add(file.SourceId);
        }
        catch (TelegramException ex) when (ex.ConcernsAccount)
        {
            throw;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            // The file is untrusted: whatever a damaged one makes the zip or list reader throw, it stays damaged.
            var temporary = ex is OperationCanceledException or RemoteFileException { Permanent: false } or TelegramException { Permanent: false } or UnauthorizedAccessException;
            var final = !temporary || file.Attempts + 1 >= MaxAttempts;
            var message = ex switch
            {
                OperationCanceledException => "Reading the file took too long.",
                RemoteFileException or TelegramException => ex.Message,
                _ => "This is not a readable app file.",
            };
            log.LogInformation("Telegram file {FileId} was not read: {Error}", file.Id, ex is RemoteFileException or TelegramException ? ex.Message : ex.GetType().Name);
            await FailedAsync(file, message, final ? ", ReadState = 'Unreadable'" : "", ct);
        }
    }

    private async Task<(TelegramChannelInfo Info, TelegramPost Post)> PostAsync(ITelegramReader reader, TelegramChannelRow channel, TelegramFileRow file,
        Dictionary<long, TelegramChannelInfo> known, CancellationToken ct)
    {
        var info = await ResolveAsync(reader, channel, known, ct);
        var post = (await reader.PostsAsync(info, [file.MessageId], ct)).FirstOrDefault(p => p.File?.FileId == file.TelegramFileId && !p.ProtectedContent);
        if (post is not null) return (info, post);
        await GoneAsync(file.SourceId, file.MessageId, ct);
        throw new TelegramException("post_removed", "The post or its file was removed.");
    }

    private Task FailedAsync(TelegramFileRow file, string message, string more, CancellationToken ct) =>
        UpdateFileAsync("Attempts = Attempts + 1, RetryAt = @retry, Error = @error" + more,
            new { file.Id, error = Cap(message, 300), retry = Now() + TimeSpan.FromMinutes(15 * Math.Pow(4, Math.Min(file.Attempts, 4))) }, ct);

    private async Task UpdateFileAsync(string set, object values, CancellationToken ct)
    {

        await using var c = await db.OpenAsync(ct);
        await c.ExecuteAsync(new CommandDefinition($"UPDATE TelegramFiles SET {set} WHERE Id = @Id", values, cancellationToken: ct));
    }

    // ------------------------------------------------------------------ copies

    /// <summary>The uploaded files that should be offered now: of approved sources, the highest versions of each app, without a takedown.
    /// The version decides, not the post's date: an old version can be posted late. Of one version and build the newest post counts.</summary>
    internal static HashSet<long> Wanted(IReadOnlyList<TelegramChannelRow> channels, IReadOnlyList<TelegramFileRow> files, IReadOnlySet<long> takenDown, int keep)
    {
        var approved = channels.Where(c => c.MayCopy).Select(c => c.SourceId).ToHashSet();
        return files.Where(f => f.TelegramFileId is not null && f.RemovedAt is null && f.ReadState == TelegramReadStates.Read && approved.Contains(f.SourceId) && !takenDown.Contains(f.Id))
            .GroupBy(f => (f.SourceId, BundleIdentifier.Canonical(f.BundleId!), f.AppName))
            .SelectMany(g => g.OrderByDescending(f => f.Version, VersionOrdering.Instance).ThenByDescending(f => f.Build, VersionOrdering.Instance)
                .ThenByDescending(f => f.PostedAt).ThenByDescending(f => f.Id).DistinctBy(f => (f.Version, f.Build)).Take(Math.Max(1, keep)))
            .Select(f => f.Id).ToHashSet();
    }

    /// <summary>The places a channel's files belong in. Without a bucket everything is kept in Telegram.</summary>
    internal static (bool Telegram, bool Cloud) Places(TelegramChannelRow? channel, string forAll, bool hasCloud) =>
        !hasCloud ? (true, false) : (channel?.Storage ?? forAll) switch
        {
            TelegramStorageModes.Cloudflare => (false, true),
            TelegramStorageModes.Both => (true, true),
            _ => (true, false),
        };

    private async Task<FileStorageSettings?> CloudAsync(CancellationToken ct) => (await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct))?.Value;

    private sealed record Copy(TelegramFileRow File, bool ToCloud);

    /// <summary>The copies to make: first those inside Telegram, which take no time.</summary>
    private async Task<List<Copy>> ToCopyAsync(IReadOnlyList<TelegramChannelRow> channels, CancellationToken ct)
    {
        var o = options.CurrentValue;
        var files = await store.FilesAsync(null, ct);
        var wanted = Wanted(channels, files, await store.TakenDownAsync(null, ct), o.KeepVersions);
        var hasCloud = await CloudAsync(ct) is not null;
        var bySource = channels.ToDictionary(c => c.SourceId);
        var free = o.MaxCloudGigabytes * 1024L * 1024 * 1024 - files.Where(f => f.CloudState != TelegramCloudStates.None).Sum(f => f.SizeBytes ?? 0);
        var copies = new List<Copy>();
        foreach (var f in files.Where(f => wanted.Contains(f.Id) && (f.RetryAt is null || f.RetryAt <= Now()) && f.SizeBytes is > 0 && f.SizeBytes <= o.MaxFileMegabytes * 1024L * 1024))
        {
            var channel = bySource[f.SourceId];
            var places = Places(channel, o.Storage, hasCloud);
            if (places.Telegram && !f.InTelegram && !Unavailable(channel)) copies.Add(new Copy(f, false));
            if (!places.Cloud || f.InCloud || (Unavailable(channel) && !f.InTelegram)) continue;
            // An upload that was cut off is already counted.
            var more = f.CloudState == TelegramCloudStates.Copying ? 0 : f.SizeBytes!.Value;
            if (more > free) continue;
            free -= more;
            copies.Add(new Copy(f, true));
        }

        return copies.OrderBy(c => c.ToCloud).ThenByDescending(c => c.File.PostedAt).ThenByDescending(c => c.File.Id).ToList();
    }

    private async Task CopyAsync(TelegramConnection.Lease lease, Dictionary<long, TelegramChannelInfo> known, HashSet<long> changed, Stopwatch watch, CancellationToken ct)
    {
        TelegramStorage? storage = null;
        // The storage channel can have been deleted, or belong to an account that was signed in before: its files are copied again.
        if ((await store.FilesAsync(null, ct)).Any(f => f.InTelegram))
            storage = await StorageAsync();

        var tried = new HashSet<(long, bool)>();
        while (watch.Elapsed < Budget && pace.MayCopy(options.CurrentValue))
        {
            // Asked again before each file, and after the pause: a source can be put away in the meantime.
            if (await NextAsync() is not var (channels, copy)) return;
            if (await pace.NextAsync(options.CurrentValue, ct))
            {
                if (await NextAsync() is not var (channelsNow, copyNow)) return;
                (channels, copy) = (channelsNow, copyNow);
            }

            var file = copy.File;
            tried.Add((file.Id, copy.ToCloud));
            var channel = channels.First(c => c.SourceId == file.SourceId);
            var name = Unsafe().Replace(Path.GetFileNameWithoutExtension(file.FileName), "-").Trim('-', '.');
            name = (name.Length == 0 ? "app" : name[..Math.Min(name.Length, 100)]) + ".ipa";
            var key = file.FileKey ?? $"{Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))}/{name}";
            try
            {
                await using var step = Step(lease.Reader, copy: true);
                if (copy.ToCloud)
                {
                    if (await CloudAsync(ct) is not { } cloud) continue;
                    await UploadAsync(lease.Reader, cloud, channel, file, key, known, ct);
                }
                else
                {
                    storage ??= await StorageAsync();
                    // Telegram copies a file from channel to channel by itself, so nothing passes through this server.
                    var (info, post) = await PostAsync(lease.Reader, channel, file, known, ct);
                    var message = await lease.Reader.CopyAsync(info, post, storage, ct);
                    await UpdateFileAsync("FileKey = @key, StorageMessageId = @message, Attempts = 0, RetryAt = NULL, Error = NULL", new { file.Id, key, message }, ct);
                }

                changed.Add(file.SourceId);
            }
            catch (Exception ex) when (ex is TelegramException t ? !t.ConcernsAccount : ex is IOException or InvalidDataException || (R2FileStorage.IsStorageError(ex) && !ct.IsCancellationRequested))
            {
                var message = R2FileStorage.IsStorageError(ex) ? "Cloudflare did not accept the file: " + R2FileStorage.Explain(ex) : ex.Message;
                log.LogWarning("Telegram file {FileId} was not copied: {Error}", file.Id, message);
                await FailedAsync(file, message, "", ct);
            }
        }

        async Task<(IReadOnlyList<TelegramChannelRow> Channels, Copy Copy)?> NextAsync()
        {
            var channels = await store.ChannelsAsync(ct);
            return (await ToCopyAsync(channels, ct)).FirstOrDefault(c => !tried.Contains((c.File.Id, c.ToCloud))) is { } next ? (channels, next) : null;
        }

        async Task<TelegramStorage> StorageAsync()
        {
            var (ensured, lost) = await connection.EnsureStorageAsync(lease, ct);
            changed.UnionWith(lost);
            return ensured;
        }
    }

    /// <summary>Copies a file to Cloudflare, from the storage channel when it is there: the original can be gone.</summary>
    private async Task UploadAsync(ITelegramReader reader, FileStorageSettings cloud, TelegramChannelRow channel, TelegramFileRow file, string key,
        Dictionary<long, TelegramChannelInfo> known, CancellationToken ct)
    {
        TelegramChannelInfo? info = null;
        TelegramPost? post = null;
        if (file.StorageMessageId is { } stored && await connection.StorageAsync(ct) is { } storage)
        {
            info = reader.StorageChannel(storage);
            post = (await reader.PostsAsync(info, [stored], ct)).FirstOrDefault(p => p.File?.FileId == file.TelegramFileId);
        }

        if (post is null) (info, post) = await PostAsync(reader, channel, file, known, ct);
        await UpdateFileAsync("FileKey = @key, CloudState = 'Copying'", new { file.Id, key }, ct);
        await using var stream = new TelegramFileStream(file.SizeBytes!.Value, (offset, length, token) => reader.ReadAsync(info!, post, offset, length, token), () => ValueTask.CompletedTask);
        await cloudStorage.UploadAsync(cloud, FileStorageSettings.ObjectKey(key), key[(key.IndexOf('/') + 1)..], file.SizeBytes.Value, Parts(stream, ct), ct);
        await UpdateFileAsync("CloudState = 'Copied', Attempts = 0, RetryAt = NULL, Error = NULL", new { file.Id }, ct);
    }

    private static async IAsyncEnumerable<byte[]> Parts(Stream stream, [EnumeratorCancellation] CancellationToken ct)
    {
        var buffer = new byte[TelegramFileStream.ChunkSize];
        while (await stream.ReadAsync(buffer, ct) is var n and > 0) yield return buffer[..n];
    }

    /// <summary>Takes files that may no longer be offered out of the catalog, deletes the copies in Cloudflare that are not
    /// needed (any more), and returns the files whose copy in Telegram is not needed.</summary>
    private async Task<List<TelegramFileRow>> RetireAsync(HashSet<long> changed, CancellationToken ct)
    {
        var files = (await store.FilesAsync(null, ct)).ToList();
        if (!files.Any(f => f.HasCopy)) return [];
        var channels = await store.ChannelsAsync(ct);
        var o = options.CurrentValue;
        var wanted = Wanted(channels, files, await store.TakenDownAsync(null, ct), o.KeepVersions);
        var cloud = await CloudAsync(ct);
        var bySource = channels.ToDictionary(c => c.SourceId);
        files = files.Where(f => f.HasCopy).ToList();
        await RetireLinksAsync(files.Where(f => !wanted.Contains(f.Id)).ToList(), changed, ct);

        // After a change of place the old copy stays until the new one exists, so the link always works.
        (bool Telegram, bool Cloud) Needed(TelegramFileRow f)
        {
            if (!wanted.Contains(f.Id)) return (false, false);
            var places = Places(bySource[f.SourceId], o.Storage, cloud is not null);
            return (places.Telegram || !f.InCloud, places.Cloud || !f.InTelegram);
        }

        foreach (var file in files.Where(f => f.CloudState != TelegramCloudStates.None && !Needed(f).Cloud))
        {
            // Keys that can no longer be read: the page says so, and the copies are deleted once they are entered again.
            if (cloud is null) break;
            try
            {
                await cloudStorage.DeleteAsync(cloud, FileStorageSettings.ObjectKey(file.FileKey!), ct);
                await UpdateFileAsync("CloudState = 'None'", new { file.Id }, ct);
            }
            catch (Exception ex) when (R2FileStorage.IsStorageError(ex) && !ct.IsCancellationRequested)
            {
                log.LogWarning("The Cloudflare copy of Telegram file {FileId} was not deleted and is tried again: {Error}", file.Id, R2FileStorage.Explain(ex));
                await UpdateFileAsync("Error = @error", new { file.Id, error = "The copy in Cloudflare could not be deleted: " + R2FileStorage.Explain(ex) }, ct);
            }
        }

        return files.Where(f => f.InTelegram && !Needed(f).Telegram).ToList();
    }

    /// <summary>Takes the links of these files out of the catalog.</summary>
    private Task<int> RetireLinksAsync(List<TelegramFileRow> files, HashSet<long> changed, CancellationToken ct) => files.Count == 0 ? Task.FromResult(0)
        : db.InTransactionAsync(async (c, tx) =>
        {
            var links = 0;
            foreach (var f in files)
            {
                var n = await c.ExecuteAsync(new CommandDefinition(
                    "UPDATE DownloadLinks SET RetiredAt = @now WHERE SourceId = @SourceId AND RIGHT(Url, CHAR_LENGTH(@FileKey)) = @FileKey AND RetiredAt IS NULL",
                    new { f.SourceId, f.FileKey, now = Now() }, tx, cancellationToken: ct));
                if (n > 0) changed.Add(f.SourceId);
                links += n;
            }

            if (links > 0) await AdminTransactional.MarkCatalogDirtyAsync(c, tx, clock.GetUtcNow(), ct);
            return links;
        }, ct);

    private async Task DeleteAsync(TelegramConnection.Lease lease, List<TelegramFileRow> files, CancellationToken ct)
    {
        if (files.Count == 0) return;
        var storage = await connection.StorageAsync(ct);
        foreach (var file in files)
        {
            try
            {
                // A channel of another account is out of reach: only its owner can delete there.
                if (storage is not null && storage.UserId == lease.Account.UserId) await lease.Reader.DeleteAsync(storage, file.StorageMessageId!.Value, ct);
            }
            catch (TelegramException ex) when (!ex.ConcernsAccount && !ex.Permanent)
            {
                log.LogWarning("The copy of Telegram file {FileId} was not deleted and is tried again: {Error}", file.Id, ex.Message);
                await UpdateFileAsync("Error = @error", new { file.Id, error = Cap("The copy could not be deleted: " + ex.Message, 300) }, ct);
                continue;
            }
            catch (TelegramException ex) when (ex.Permanent)
            {
                // The storage channel itself is gone, and the copy with it.
            }

            await UpdateFileAsync("StorageMessageId = NULL, Error = NULL, Attempts = 0, RetryAt = NULL", new { file.Id }, ct);
        }
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Asks for a fetch of the changed sources, which reads the new document (<see cref="TelegramDocuments"/>).</summary>
    private async Task FetchAsync(HashSet<long> sources)
    {
        if (sources.Count == 0) return;
        var polled = (await store.ChannelsAsync(CancellationToken.None)).Where(c => sources.Contains(c.SourceId) && SourceLifecycle.IsPolled(c.Status)).ToList();
        await db.InTransactionAsync(async (c, tx) =>
        {
            foreach (var s in polled)
                await AdminTransactional.EnqueueRequestAsync(c, tx, JobType.FetchSource, s.SourceId, AdminSourceService.FetchKey(s.SourceId), clock.GetUtcNow(),
                    AdminSourceService.RefreshPriority, AdminSourceService.FetchMaxAttempts, CancellationToken.None);
            return 0;
        }, CancellationToken.None);
    }

    private DateTime Now() => clock.GetUtcNow().UtcDateTime;
    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));
    private static string? Cap(string? s, int max) => string.IsNullOrEmpty(s) ? null : s.Length <= max ? s : s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)];
}
