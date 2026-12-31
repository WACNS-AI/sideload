using System.Globalization;
using System.Text.RegularExpressions;
using Dapper;
using IPAHub.Application.Ports;
using IPAHub.Contracts.Admin;
using IPAHub.Domain;
using IPAHub.Infrastructure.Persistence;
using IPAHub.Infrastructure.Telegram;
using Microsoft.Extensions.Options;

namespace IPAHub.Infrastructure.Admin;

/// <summary>The Telegram account and the channels as the admin page shows them. A singleton: a sign-in takes
/// several requests, and its connection is held here in between. Changes are audited without any secret.</summary>
public sealed class AdminTelegramService(Db db, TelegramStore store, TelegramConnection connection, TelegramDownloads downloads, TelegramPace pace, IntegrationSecretStore secrets,
    ITelegramGateway gateway, IFileStorage cloudStorage, IJobQueue jobs, IAuditLog audit, IOptionsMonitor<TelegramOptions> options, TimeProvider clock) : IAsyncDisposable
{
    private const string TargetType = "Telegram";
    private static readonly TimeSpan SignInLimit = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan PhoneLimit = TimeSpan.FromSeconds(15);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (ITelegramSignIn SignIn, string Step, string Reason, DateTimeOffset StartedAt)? _open;

    public async Task<TelegramPageDto> GetAsync(CancellationToken ct)
    {
        await store.LoadPaceAsync(pace, ct);
        var o = options.CurrentValue;
        var today = pace.Today;
        var account = await AccountAsync(ct);
        var cloud = await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct);
        // A wait that is over is no news.
        var problem = connection.ProblemOf(account?.Revision) is { } p && !(p.IsWait && p.PausedUntil <= clock.GetUtcNow()) ? p : null;
        var files = await store.FilesAsync(null, ct);
        var bySource = files.ToLookup(f => f.SourceId);
        var channels = (await store.ChannelsAsync(ct)).Select(c => new TelegramChannelDto(c.SourceId, c.CanonicalUrl, c.Title, c.Status.ToString(), c.MayCopy,
            bySource[c.SourceId].Count(f => f.RemovedAt is null), bySource[c.SourceId].Count(f => f.InTelegram || f.InCloud), c.Storage, c.Complete,
            AdminSupport.Utc(c.ScannedAt), c.ErrorMessage)).ToList();
        return new TelegramPageDto(
            account is null ? null : new TelegramAccountDto(account.Value?.DisplayName ?? "", Hint(account.Value?.Phone), account.Value is not null, account.UpdatedAt, problem?.Message, problem?.PausedUntil, problem is not null && problem.IsWait),
            options.CurrentValue.Storage, files.Count(f => f.InTelegram), files.Where(f => f.InTelegram).Sum(f => f.SizeBytes ?? 0), downloads.Active, options.CurrentValue.MaxDownloads,
            cloud is null ? null : Dto(cloud.Value, cloud.UpdatedAt), files.Count(f => f.InCloud), CloudBytes(files), MaxCloudBytes,
            o.Pace, pace.Seconds(o), pace.Waits, pace.SafeSeconds(o), today.Reads, o.MaxReadsPerDay, today.Copies, o.MaxCopiesPerDay, pace.RestUntil(o), channels);
    }

    /// <summary>The stored account. One stored without its number gets it from Telegram once; when that fails, the page works without.</summary>
    private async Task<StoredSecret<TelegramAccount>?> AccountAsync(CancellationToken ct)
    {
        var account = await secrets.GetAsync<TelegramAccount>(IntegrationSecretStore.Telegram, ct);
        if (account?.Value is not { Phone: null }) return account;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(PhoneLimit);
        try
        {
            await using var lease = await connection.UseAsync(limit.Token);
        }
        catch (Exception ex) when (ex is TelegramException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            return account;
        }

        return await secrets.GetAsync<TelegramAccount>(IntegrationSecretStore.Telegram, ct);
    }

    /// <summary>The first three and the last two digits: enough to recognise the account in a screenshot-safe way.</summary>
    internal static string? Hint(string? phone) => phone is { Length: >= 7 } ? $"+{phone[..3]} •••• {phone[^2..]}" : null;

    public async Task<AdminResult<TelegramPhoneDto>> PhoneAsync(CancellationToken ct) =>
        (await AccountAsync(ct))?.Value?.Phone is { Length: > 0 } phone
            ? AdminResult<TelegramPhoneDto>.Ok(new TelegramPhoneDto("+" + phone))
            : AdminResult<TelegramPhoneDto>.NotFound("The number is not known. Try again when Telegram can be reached.");

    private long MaxCloudBytes => options.CurrentValue.MaxCloudGigabytes * 1024L * 1024 * 1024;
    private static long CloudBytes(IEnumerable<TelegramFileRow> files) => files.Where(f => f.CloudState != TelegramCloudStates.None).Sum(f => f.SizeBytes ?? 0);
    private static TelegramCloudDto Dto(FileStorageSettings? s, DateTimeOffset at) => new(s?.AccountId, s?.Bucket, s?.PublicBaseUrl, s is not null, at);

    /// <summary>The newest 200 files of a channel, so that an owner can judge it before approving it.</summary>
    public async Task<AdminResult<IReadOnlyList<TelegramFileDto>>> FilesAsync(long sourceId, CancellationToken ct)
    {
        var channels = await store.ChannelsAsync(ct);
        if (channels.FirstOrDefault(c => c.SourceId == sourceId) is not { } channel) return AdminResult<IReadOnlyList<TelegramFileDto>>.NotFound($"Source {sourceId} is not a Telegram channel.");
        var files = await store.FilesAsync(sourceId, ct);
        var wanted = TelegramSyncService.Wanted(channels, files, await store.TakenDownAsync(null, ct), options.CurrentValue.KeepVersions);
        var max = options.CurrentValue.MaxFileMegabytes * 1024L * 1024;
        var hasCloud = await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct) is { Value: not null };
        var onlyCloud = !TelegramSyncService.Places(channel, options.CurrentValue.Storage, hasCloud).Telegram;
        var free = MaxCloudBytes - CloudBytes(await store.FilesAsync(null, ct));
        return AdminResult<IReadOnlyList<TelegramFileDto>>.Ok(files.Where(f => f.RemovedAt is null).Take(200).Select(f => new TelegramFileDto(f.Id, f.MessageId, f.FileName,
            f.SizeBytes, AdminSupport.Utc(f.PostedAt), f.AppName, f.BundleId, f.Version, f switch
            {
                { ReadState: TelegramReadStates.Found } => TelegramFileStates.Waiting,
                { ReadState: TelegramReadStates.Unreadable } => TelegramFileStates.Unreadable,
                { LinkUrl: not null } => TelegramFileStates.Linked,
                _ when f.InTelegram || f.InCloud => TelegramFileStates.Stored,
                _ when !wanted.Contains(f.Id) => TelegramFileStates.NotCopied,
                _ when f.SizeBytes > max => TelegramFileStates.TooLarge,
                _ when onlyCloud && f.CloudState == TelegramCloudStates.None && f.SizeBytes > free => TelegramFileStates.StorageFull,
                _ => TelegramFileStates.ToCopy,
            }, f.InTelegram, f.InCloud, f.Error)).ToList());
    }

    // ------------------------------------------------------------------ account

    public async Task<AdminResult<TelegramSignInDto>> StartSignInAsync(StartTelegramSignInRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<TelegramSignInDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<TelegramSignInDto>.Invalid(reasonError);
        if (req.ApiId <= 0) return AdminResult<TelegramSignInDto>.Invalid("apiId must be the number shown at my.telegram.org.");
        if (!Matches(req.ApiHash, TelegramLimits.ApiHashPattern)) return AdminResult<TelegramSignInDto>.Invalid("apiHash must be the 32 characters shown at my.telegram.org.");
        var phone = new string((req.Phone ?? "").Where(char.IsAsciiDigit).ToArray());
        if (phone.Length is < 7 or > 15) return AdminResult<TelegramSignInDto>.Invalid("phone must be a full number with its country code.");
        if (req.Reason.Contains(req.ApiHash, StringComparison.Ordinal)) return AdminResult<TelegramSignInDto>.Invalid("Do not put the API hash into the reason.");

        await _gate.WaitAsync(ct);
        try
        {
            await CloseAsync();
            _open = (gateway.BeginSignIn(req.ApiId, req.ApiHash), "", req.Reason, clock.GetUtcNow());
            return await StepAsync("+" + phone, actor, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<AdminResult<TelegramSignInDto>> ContinueSignInAsync(ContinueTelegramSignInRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req?.Value is not { Length: > 0 and <= TelegramLimits.SecretMax } value) return AdminResult<TelegramSignInDto>.Invalid("value is required.");
        await _gate.WaitAsync(ct);
        try
        {
            if (_open is { } open && clock.GetUtcNow() - open.StartedAt <= SignInLimit) return await StepAsync(value, actor, ct);
            await CloseAsync();
            return AdminResult<TelegramSignInDto>.Conflict("No sign-in is open. Start again.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CancelSignInAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await CloseAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<AdminResult<TelegramSignInDto>> StepAsync(string value, AdminActor actor, CancellationToken ct)
    {
        var open = _open!.Value;
        string? next;
        try
        {
            next = await open.SignIn.SendAsync(value, ct);
        }
        catch (Exception ex)
        {
            await CloseAsync();
            if (ex is not TelegramException) throw;
            return AdminResult<TelegramSignInDto>.Invalid(ex.Message);
        }

        if (next is "verification_code" or "password")
        {
            var step = next == "password" ? TelegramSignInSteps.Password : TelegramSignInSteps.Code;
            _open = open with { Step = step };
            return AdminResult<TelegramSignInDto>.Ok(new TelegramSignInDto(step));
        }

        if (next is not null)
        {
            await CloseAsync();
            return AdminResult<TelegramSignInDto>.Invalid(next == "name"
                ? "This number has no Telegram account. Create one in the Telegram app first."
                : "Telegram asks for something Sideload does not support. Sign in to this account once in the Telegram app, then try again.");
        }

        var account = open.SignIn.Account;
        // Limits are per account. After a sign-out it is not known which one it was, so what was learned is kept.
        await store.LoadPaceAsync(pace, ct);
        if (await secrets.GetAsync<TelegramAccount>(IntegrationSecretStore.Telegram, ct) is { Value: { } before } && before.UserId != account.UserId)
        {
            pace.Reset();
            await store.SavePaceAsync(pace, clock.GetUtcNow(), ct);
        }

        await db.InTransactionAsync(async (c, tx) =>
        {
            var now = clock.GetUtcNow();
            await secrets.SetAsync(c, tx, IntegrationSecretStore.Telegram, account, now, ct);
            await audit.AuditAsync(c, tx, actor, "telegram.sign-in", TargetType, null, open.Reason, null, new { account.DisplayName }, now);
            await EnqueueAsync(c, tx, now, ct);
            return 0;
        }, ct);
        await CloseAsync();
        return AdminResult<TelegramSignInDto>.Ok(new TelegramSignInDto(TelegramSignInSteps.Done));
    }

    private async Task CloseAsync()
    {
        if (_open is not { } open) return;
        _open = null;
        await open.SignIn.DisposeAsync();
    }

    public async Task<AdminResult<TelegramSignedOutDto>> SignOutAsync(string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<TelegramSignedOutDto>.Invalid(reasonError);
        if (await secrets.GetAsync<TelegramAccount>(IntegrationSecretStore.Telegram, ct) is not { } stored)
            return AdminResult<TelegramSignedOutDto>.NotFound("No Telegram account is signed in.");
        var ended = false;
        try
        {
            if (stored.Value is { } account)
            {
                await gateway.SignOutAsync(account, ct);
                ended = true;
            }
        }
        catch (TelegramException ex)
        {
            ended = ex.SignedOut;
        }

        await db.InTransactionAsync(async (c, tx) =>
        {
            await IntegrationSecretStore.DeleteAsync(c, tx, IntegrationSecretStore.Telegram, ct);
            await audit.AuditAsync(c, tx, actor, "telegram.sign-out", TargetType, null, reason!, new { stored.Value?.DisplayName }, new { EndedAtTelegram = ended }, clock.GetUtcNow());
            return 0;
        }, ct);
        return AdminResult<TelegramSignedOutDto>.Ok(new TelegramSignedOutDto(ended));
    }

    // ------------------------------------------------------------------ private channels

    /// <summary>Telegram's own wait after too many joins. It says nothing about reading channels, so those go on.</summary>
    private DateTimeOffset _joinAfter;

    public async Task<AdminResult<IReadOnlyList<TelegramPrivateChannelDto>>> PrivateChannelsAsync(CancellationToken ct)
    {
        try
        {
            await using var lease = await connection.UseAsync(ct);
            try
            {
                var storage = await connection.StorageAsync(ct);
                var joined = (await lease.Reader.PrivateChannelsAsync(ct)).Where(c => c.Id != storage?.ChannelId);
                var sources = await store.ChannelsAsync(ct);
                return AdminResult<IReadOnlyList<TelegramPrivateChannelDto>>.Ok(joined.OrderBy(c => c.Title, StringComparer.OrdinalIgnoreCase).Select(c => Dto(c, sources)).ToList());
            }
            catch (TelegramException ex) when (ex.ConcernsAccount)
            {
                await lease.ReportAsync(ex);
                throw;
            }
        }
        catch (TelegramException ex)
        {
            return AdminResult<IReadOnlyList<TelegramPrivateChannelDto>>.Conflict(ex.Message);
        }
    }

    private static TelegramPrivateChannelDto Dto(TelegramJoinedChannel c, IReadOnlyList<TelegramChannelRow> sources)
    {
        var url = TelegramChannelUrl.OfPrivate(c.Id);
        return new(url, c.Title, c.ProtectedContent, sources.FirstOrDefault(s => s.ChannelId == c.Id || s.CanonicalUrl == url)?.SourceId);
    }

    /// <summary>Joins one private channel. One at a time: Telegram limits accounts that join many.</summary>
    public async Task<AdminResult<TelegramJoinDto>> JoinAsync(JoinTelegramChannelRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<TelegramJoinDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<TelegramJoinDto>.Invalid(reasonError);
        if (!TelegramChannelUrl.TryParseInvite(req.Link, out var key))
            return AdminResult<TelegramJoinDto>.Invalid("link must be an invitation link to a private channel, such as https://t.me/+AbCdEfGh123.");
        if (req.Reason.Contains(key, StringComparison.Ordinal)) return AdminResult<TelegramJoinDto>.Invalid("Do not put the invitation link into the reason.");

        await _gate.WaitAsync(ct);
        try
        {
            if (_joinAfter > clock.GetUtcNow()) return AdminResult<TelegramJoinDto>.Conflict(JoinLater());
            await using var lease = await connection.UseAsync(ct);
            TelegramJoin join;
            try
            {
                join = await lease.Reader.JoinAsync(key, ct);
            }
            catch (TelegramException ex) when (ex.RetryAfter is { } wait)
            {
                _joinAfter = clock.GetUtcNow() + wait;
                return AdminResult<TelegramJoinDto>.Conflict(JoinLater());
            }
            catch (TelegramException ex) when (ex.ConcernsAccount)
            {
                await lease.ReportAsync(ex);
                throw;
            }

            var result = join.Channel is null ? TelegramJoinResults.Requested : join.WasMember ? TelegramJoinResults.AlreadyJoined : TelegramJoinResults.Joined;
            // Joined at Telegram by now, whether or not the browser still waits.
            if (!join.WasMember)
                await db.InTransactionAsync(async (c, tx) =>
                {
                    await audit.AuditAsync(c, tx, actor, "telegram.join", TargetType, null, req.Reason, null, new { join.Title, ChannelId = join.Channel?.Id, Result = result }, clock.GetUtcNow());
                    return 0;
                }, CancellationToken.None);
            return AdminResult<TelegramJoinDto>.Ok(new TelegramJoinDto(result, join.Title, join.Channel is { } joined ? Dto(joined, await store.ChannelsAsync(ct)) : null));
        }
        catch (TelegramException ex)
        {
            return ex.Permanent ? AdminResult<TelegramJoinDto>.Invalid(ex.Message) : AdminResult<TelegramJoinDto>.Conflict(ex.Message);
        }
        finally
        {
            _gate.Release();
        }

        string JoinLater() => $"Telegram limits how often an account may join channels. Try again in {Math.Max(1, (int)Math.Ceiling((_joinAfter - clock.GetUtcNow()).TotalMinutes))} min.";
    }

    // ------------------------------------------------------------------ where files are kept

    public async Task<AdminResult<TelegramCloudDto>> SaveCloudAsync(SaveTelegramCloudRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<TelegramCloudDto>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<TelegramCloudDto>.Invalid(reasonError);
        if (!Matches(req.AccountId, TelegramLimits.AccountIdPattern)) return AdminResult<TelegramCloudDto>.Invalid("accountId must be the 32 characters of the Cloudflare account ID.");
        if (!Matches(req.Bucket, TelegramLimits.BucketPattern)) return AdminResult<TelegramCloudDto>.Invalid("bucket must be the name of an R2 bucket.");
        if (!Matches(req.AccessKeyId, TelegramLimits.KeyPattern) || !Matches(req.SecretAccessKey, TelegramLimits.KeyPattern))
            return AdminResult<TelegramCloudDto>.Invalid("accessKeyId and secretAccessKey must be the two keys Cloudflare showed for the token.");
        if (req.Reason.Contains(req.SecretAccessKey, StringComparison.Ordinal)) return AdminResult<TelegramCloudDto>.Invalid("Do not put the secret key into the reason.");
        if (!UrlCanonicalizer.TryCanonicalize(req.PublicBaseUrl ?? "", out var url) || new Uri(url) is not { PathAndQuery: "/", IsDefaultPort: true } address)
            return AdminResult<TelegramCloudDto>.Invalid("publicBaseUrl must be an https address without a path, such as https://files.example.com.");

        var settings = new FileStorageSettings(req.AccountId, req.Bucket, req.AccessKeyId, req.SecretAccessKey, "https://" + address.Host);
        var stored = await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct);
        if (stored?.Value is { } old && (old.AccountId, old.Bucket) != (settings.AccountId, settings.Bucket) && await HasCloudFilesAsync(ct))
            return AdminResult<TelegramCloudDto>.Conflict(CloudInUse);
        if (await cloudStorage.CheckAsync(settings, ct) is { } problem) return AdminResult<TelegramCloudDto>.Invalid(problem);

        var now = clock.GetUtcNow();
        await db.InTransactionAsync(async (c, tx) =>
        {
            await secrets.SetAsync(c, tx, IntegrationSecretStore.Cloud, settings, now, ct);
            await audit.AuditAsync(c, tx, actor, "telegram.cloud", TargetType, null, req.Reason, Shown(stored?.Value), Shown(settings), now);
            await EnqueueAsync(c, tx, now, ct);
            return 0;
        }, ct);
        return AdminResult<TelegramCloudDto>.Ok(Dto(settings, now));
    }

    private const string CloudInUse = "Files are still kept in this bucket. Set every channel to Telegram first; a file whose original post is gone stays in Cloudflare until its source is put away.";

    private static object? Shown(FileStorageSettings? s) => s is null ? null : new { s.AccountId, s.Bucket, s.PublicBaseUrl };

    private async Task<bool> HasCloudFilesAsync(CancellationToken ct) => (await store.FilesAsync(null, ct)).Any(f => f.CloudState != TelegramCloudStates.None);

    /// <summary>Forgets the bucket. Refused while it holds files: they would stay public with nobody to delete them.</summary>
    public async Task<AdminResult<bool>> RemoveCloudAsync(string? reason, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(reason) is { } reasonError) return AdminResult<bool>.Invalid(reasonError);
        if (await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct) is not { } stored) return AdminResult<bool>.NotFound("No Cloudflare storage is set up.");
        if (await HasCloudFilesAsync(ct)) return AdminResult<bool>.Conflict(CloudInUse);
        await db.InTransactionAsync(async (c, tx) =>
        {
            await IntegrationSecretStore.DeleteAsync(c, tx, IntegrationSecretStore.Cloud, ct);
            await audit.AuditAsync(c, tx, actor, "telegram.cloud-remove", TargetType, null, reason!, Shown(stored.Value), null, clock.GetUtcNow());
            return 0;
        }, ct);
        return AdminResult<bool>.Ok(true);
    }

    public async Task<AdminResult<bool>> SetChannelStorageAsync(long sourceId, SetTelegramChannelStorageRequest req, AdminActor actor, CancellationToken ct)
    {
        if (req is null) return AdminResult<bool>.Invalid("A request body is required.");
        if (AdminValidation.CheckReason(req.Reason) is { } reasonError) return AdminResult<bool>.Invalid(reasonError);
        if (req.Storage is not null && !TelegramStorageModes.All.Contains(req.Storage)) return AdminResult<bool>.Invalid("storage must be Telegram, Cloudflare, Both or null.");
        if ((await store.ChannelsAsync(ct)).FirstOrDefault(c => c.SourceId == sourceId) is not { } channel) return AdminResult<bool>.NotFound($"Source {sourceId} is not a Telegram channel.");
        if (req.Storage is not (null or TelegramStorageModes.Telegram) && await secrets.GetAsync<FileStorageSettings>(IntegrationSecretStore.Cloud, ct) is not { Value: not null })
            return AdminResult<bool>.Conflict("Set up Cloudflare on the Telegram page first.");
        await db.InTransactionAsync(async (c, tx) =>
        {
            await c.ExecuteAsync(new CommandDefinition("INSERT INTO TelegramChannels (SourceId, Storage) VALUES (@sourceId, @Storage) ON DUPLICATE KEY UPDATE Storage = @Storage",
                new { sourceId, req.Storage }, tx, cancellationToken: ct));
            await audit.AuditAsync(c, tx, actor, "telegram.channel-storage", "Source", sourceId.ToString(CultureInfo.InvariantCulture), req.Reason, new { channel.Storage }, new { req.Storage }, clock.GetUtcNow());
            await EnqueueAsync(c, tx, clock.GetUtcNow(), ct);
            return 0;
        }, ct);
        return AdminResult<bool>.Ok(true);
    }

    // ------------------------------------------------------------------ sync

    /// <summary>Ends a rest before its time.</summary>
    public async Task<AdminResult<bool>> ResumeAsync(ResumeTelegramRequest? req, AdminActor actor, CancellationToken ct)
    {
        if (AdminValidation.CheckReason(req?.Reason) is { } reasonError) return AdminResult<bool>.Invalid(reasonError);
        await store.LoadPaceAsync(pace, ct);
        if (pace.RestUntil(options.CurrentValue) is not { } until) return AdminResult<bool>.Conflict("Sideload is not resting.");
        await db.InTransactionAsync(async (c, tx) =>
        {
            var now = clock.GetUtcNow();
            await audit.AuditAsync(c, tx, actor, "telegram.resume", TargetType, null, req!.Reason, new { RestUntil = until }, null, now);
            await EnqueueAsync(c, tx, now, ct);
            return 0;
        }, ct);
        pace.Resume();
        await store.SavePaceAsync(pace, clock.GetUtcNow(), ct);
        return AdminResult<bool>.Ok(true);
    }

    public async Task<bool> SyncNowAsync(CancellationToken ct)
    {
        // Every channel becomes due, so the run looks at all of them.
        await using (var c = await db.OpenAsync(ct))
            await c.ExecuteAsync(new CommandDefinition("UPDATE TelegramChannels SET TriedAt = NULL, RecheckedAt = NULL", cancellationToken: ct));
        return await jobs.EnqueueAsync(JobType.TelegramSync, null, TelegramSyncService.JobKey, clock.GetUtcNow(), 50, null, ct);
    }

    private static Task EnqueueAsync(MySqlConnector.MySqlConnection c, MySqlConnector.MySqlTransaction tx, DateTimeOffset now, CancellationToken ct) =>
        AdminTransactional.EnqueueRequestAsync(c, tx, JobType.TelegramSync, null, TelegramSyncService.JobKey, now, 50, 3, ct);

    private static bool Matches(string? value, string pattern) => value is not null && Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant) && !value.EndsWith('\n');

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        _gate.Dispose();
    }
}
