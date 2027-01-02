using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using IPAHub.Application.Ingestion;
using IPAHub.Application.Ports;
using IPAHub.Domain;
using IPAHub.Infrastructure.Telegram;
using IPAHub.IntegrationTests.Admin;
using IPAHub.IntegrationTests.Infrastructure;
using IPAHub.UnitTests.Icons;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static IPAHub.IntegrationTests.Admin.AdminTestData;

namespace IPAHub.IntegrationTests.Telegram;

/// <summary>A Telegram channel from sign-in to public listing and takedown (ADR 0016), with a made-up Telegram and Cloudflare.</summary>
public sealed class TelegramSourceTests(MySqlFixture db) : IClassFixture<MySqlFixture>, IAsyncLifetime
{
    private const string Hash = "0123456789abcdef0123456789abcdef";
    private const string Secret = "supersecretkeysupersecretkey0123";
    private readonly FakeTelegram _telegram = new();
    private readonly FakeStorage _storage = new();
    private HostFactory _root = null!;
    private WebApplicationFactory<Program> _host = null!;
    private HttpClient _owner = null!;

    public Task InitializeAsync()
    {
        if (!MySqlFixture.Available) return Task.CompletedTask;
        _root = new HostFactory(db);
        _host = _root.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddSingleton<ITelegramGateway>(_telegram);
            s.AddSingleton<IFileStorage>(_storage);
            s.AddSingleton<ISafeFetcher>(_telegram);
        }));
        _owner = Client(_host, "olivia", "Owner");
        return CleanAsync();
    }

    /// <summary>The tests of a class share a database.</summary>
    private async Task CleanAsync()
    {
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("DELETE FROM ModerationActions; DELETE FROM TelegramFiles; DELETE FROM IntegrationSecrets; DELETE FROM TelegramPace; DELETE FROM Sources WHERE Format = 'Telegram'");
    }

    public async Task DisposeAsync()
    {
        if (!MySqlFixture.Available) return;
        _owner.Dispose();
        await _host.DisposeAsync();
        await _root.DisposeAsync();
    }

    private sealed class FakeStorage : IFileStorage
    {
        public ConcurrentDictionary<string, byte[]> Files { get; } = [];
        public bool Down { get; set; }

        public async Task<string> UploadAsync(FileStorageSettings settings, string key, string fileName, long size, IAsyncEnumerable<byte[]> parts, CancellationToken ct)
        {
            using var all = new MemoryStream();
            await foreach (var p in parts) all.Write(p);
            if (Down) throw new HttpRequestException("down");
            Assert.Equal(size, all.Length);
            Files[key] = all.ToArray();
            return Convert.ToHexStringLower(SHA256.HashData(all.ToArray()));
        }

        public Task DeleteAsync(FileStorageSettings settings, string key, CancellationToken ct)
        {
            if (Down) throw new HttpRequestException("down");
            Files.TryRemove(key, out _);
            return Task.CompletedTask;
        }

        public Task<string?> CheckAsync(FileStorageSettings settings, CancellationToken ct) => Task.FromResult(settings.Bucket == "wrong" ? "no such bucket" : null);
    }

    private sealed class FakeTelegram : ITelegramGateway, ITelegramReader, ISafeFetcher
    {
        public sealed record Post(int Id, string? Name, byte[]? Content, string Text = "", string[]? Links = null, bool Protected = false);

        public List<Post> Channel { get; } = [];
        public Dictionary<string, byte[]> Web { get; } = [];
        public long ChannelId { get; set; } = 77;
        public TelegramException? Fails { get; set; }
        public int Opened { get; private set; }
        /// <summary>The private storage channel.</summary>
        public ConcurrentDictionary<int, Post> Kept { get; } = [];
        public int StorageChannels { get; private set; }
        public int Waits { get; private set; }
        public bool CopyWaits { get; set; }
        public List<long> CopiedAt { get; } = [];
        public string? PhoneAtSignIn { get; set; } = "97312345678";
        public string? Phone => "97312345678";
        public bool StorageDeleted { get; set; }
        public long User { get; set; } = 5;
        public bool CloudReachable { get; set; } = true;
        /// <summary>Holds reads back, so that a download stays open.</summary>
        public TaskCompletionSource? Slow { get; set; }
        private static readonly object StorageHandle = new();

        public ITelegramSignIn BeginSignIn(int apiId, string apiHash) => new SignIn(apiId, apiHash, this);

        private sealed class SignIn(int id, string hash, FakeTelegram t) : ITelegramSignIn
        {
            public TelegramAccount Account => new(id, hash, t.User, "@reader", Encoding.ASCII.GetBytes("session-bytes"), t.PhoneAtSignIn);
            public Task<string?> SendAsync(string value, CancellationToken ct) => Task.FromResult(value switch
            {
                "+97312345678" => "verification_code", "+97300000000" => "name", "11111" => "password", "hunter2" => null, _ => (string?)"verification_code",
            });
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }

        public Task<ITelegramReader> OpenAsync(TelegramAccount account, CancellationToken ct)
        {
            Opened++;
            return Fails is { SignedOut: true } ? throw Fails : Task.FromResult<ITelegramReader>(this);
        }

        public Task SignOutAsync(TelegramAccount account, CancellationToken ct) => Task.CompletedTask;
        public byte[] Session => Encoding.ASCII.GetBytes("session-later");

        public Task<TelegramChannelInfo> ResolveAsync(string name, CancellationToken ct) =>
            Fails is not null ? throw Fails : Task.FromResult(new TelegramChannelInfo(ChannelId, name, "The Channel", "About it", false, this));

        /// <summary>The private channels the account is in. Their posts are <see cref="Channel"/>.</summary>
        public List<TelegramJoinedChannel> Joined { get; } = [];
        public TelegramException? JoinFails { get; set; }
        public int JoinCalls { get; private set; }

        public Task<TelegramChannelInfo> ResolveJoinedAsync(long id, CancellationToken ct) => Joined.FirstOrDefault(c => c.Id == id) is { } c
            ? Task.FromResult(new TelegramChannelInfo(id, "", c.Title, "Join t.me/+SecretKey99", false, this))
            : throw new TelegramException("channel_private", "private", permanent: true);

        public Task<IReadOnlyList<TelegramJoinedChannel>> PrivateChannelsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TelegramJoinedChannel>>(Joined.ToList());

        public Task<TelegramJoin> JoinAsync(string inviteKey, CancellationToken ct)
        {
            JoinCalls++;
            if (JoinFails is not null) throw JoinFails;
            if (inviteKey == "NeedsAnAdmin") return Task.FromResult(new TelegramJoin(null, "Careful", false));
            var member = Joined.FirstOrDefault(c => c.Id == 501);
            if (member is null) Joined.Add(new TelegramJoinedChannel(501, "Secret apps", false));
            return Task.FromResult(new TelegramJoin(Joined.First(c => c.Id == 501), "Secret apps", member is not null));
        }

        private static TelegramPost Convert(Post p) => new(p.Id, new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(p.Id), p.Text, p.Protected,
            p.Content is null ? null : new TelegramUpload(BitConverter.ToInt64(SHA256.HashData(p.Content)), p.Name!, p.Content.Length, p), p.Links ?? []);

        /// <summary>Pages of posts until Telegram asks for a wait; negative: never.</summary>
        public int PagesUntilWait { get; set; } = -1;
        public List<int> Asked { get; } = [];

        public Task<IReadOnlyList<TelegramPost>> HistoryAsync(TelegramChannelInfo channel, int before, int after, CancellationToken ct)
        {
            if (PagesUntilWait-- == 0) throw new TelegramException("telegram_wait", "Telegram asked to wait 29 seconds.", retryAfter: TimeSpan.FromMilliseconds(1));
            Asked.Add(before);
            return Task.FromResult<IReadOnlyList<TelegramPost>>(Channel.Where(p => (before == 0 || p.Id < before) && p.Id > after).OrderByDescending(p => p.Id).Take(100).Select(Convert).ToList());
        }

        public Task<IReadOnlyList<TelegramPost>> PostsAsync(TelegramChannelInfo channel, IReadOnlyCollection<int> ids, CancellationToken ct)
        {
            if (ids.Count > 1 && channel.Handle != StorageHandle)
            {
                if (RechecksUntilWait-- == 0) throw new TelegramException("telegram_wait", "Telegram asked to wait 29 seconds.", retryAfter: TimeSpan.FromMilliseconds(1));
                Rechecked.Add(ids.Min());
            }

            return Fails is not null ? throw Fails : Task.FromResult<IReadOnlyList<TelegramPost>>((channel.Handle == StorageHandle ? Kept.Values : Channel.AsEnumerable()).Where(p => ids.Contains(p.Id)).Select(Convert).ToList());
        }

        /// <summary>The first post of each group that was looked up again.</summary>
        public List<int> Rechecked { get; } = [];
        public int RechecksUntilWait { get; set; } = -1;

        public async Task<byte[]> ReadAsync(TelegramChannelInfo channel, TelegramPost post, long offset, int length, CancellationToken ct)
        {
            Assert.Equal(0, offset % length);
            if (Slow is { } slow && offset > 0) await slow.Task.WaitAsync(ct);
            var content = ((Post)post.File!.Handle).Content!;
            return content[(int)offset..(int)Math.Min(content.Length, offset + length)];
        }

        public Task<TelegramStorage> CreateStorageAsync(CancellationToken ct)
        {
            Kept.Clear();
            StorageDeleted = false;
            return Task.FromResult(new TelegramStorage(User, ++StorageChannels, 1));
        }

        public Task<bool> StorageExistsAsync(TelegramStorage storage, CancellationToken ct) => Task.FromResult(storage.ChannelId == StorageChannels && !StorageDeleted);
        public TelegramChannelInfo StorageChannel(TelegramStorage storage) => new(storage.ChannelId, "", "Sideload storage", null, false, StorageHandle);

        public Task<int> CopyAsync(TelegramChannelInfo from, TelegramPost post, TelegramStorage storage, CancellationToken ct)
        {
            if (CopyWaits) Waits++;
            CopiedAt.Add(System.Diagnostics.Stopwatch.GetTimestamp());
            var id = Kept.Keys.DefaultIfEmpty(1).Max() + 1;
            Kept[id] = (Post)post.File!.Handle with { Id = id };
            return Task.FromResult(id);
        }

        public Task DeleteAsync(TelegramStorage storage, int postId, CancellationToken ct)
        {
            Kept.TryRemove(postId, out _);
            return Task.CompletedTask;
        }

        public Task<FetchResponse> GetAsync(FetchRequest request, CancellationToken ct)
        {
            if (!Web.TryGetValue(request.Url, out var file)) return Task.FromResult(new FetchResponse { Status = FetchStatus.Failed, ErrorCode = "http_404", Permanent = true });
            var from = (int)request.Range!.Value.From;
            return Task.FromResult(new FetchResponse
            {
                Status = FetchStatus.Ok, Body = file[from..(int)Math.Min(file.Length, from + request.Range.Value.Length)], ContentHash = "x", TotalLength = file.Length,
            });
        }

        public Task<LinkProbeResult> ProbeAsync(string url, TimeSpan deadline, CancellationToken ct) =>
            Task.FromResult(new LinkProbeResult(CloudReachable ? LinkState.Available : LinkState.Unknown, null, "HEAD", null, TimeSpan.Zero, null));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static byte[] Ipa(string id, string name, string version, int padding = 0) => IconFixtures.Ipa(
        ("Payload/A.app/Info.plist", IconFixtures.XmlInfo($"<key>CFBundleIdentifier</key><string>{id}</string><key>CFBundleName</key><string>{name}</string>"
            + $"<key>CFBundleShortVersionString</key><string>{version}</string><key>MinimumOSVersion</key><string>15.0</string>")),
        ("Payload/A.app/A", RandomNumberGenerator.GetBytes(padding)));

    /// <summary>What the storage channel and the bucket hold.</summary>
    private string[] InTelegram() => _telegram.Kept.Values.Select(p => p.Name!).Order().ToArray();
    private string[] InCloud() => _storage.Files.Keys.Select(k => k[(k.LastIndexOf('/') + 1)..]).Order().ToArray();

    private async Task PlaceAsync(long id, string? storage)
    {
        var answer = await _owner.PutAsJsonAsync($"/api/v1/admin/telegram/channels/{id}/storage", new { storage, reason = "choose a place" });
        Assert.True(answer.StatusCode == HttpStatusCode.NoContent, await answer.Content.ReadAsStringAsync());
    }

    private HttpClient Visitor() => _host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

    private async Task<string> PathAsync(string bundle) => new Uri((await PublicAsync()).Single(l => l.StartsWith(bundle + " ", StringComparison.Ordinal)).Split(' ')[2]).AbsolutePath;

    private async Task SetUpAsync()
    {
        var signIn = await (await _owner.PostJson("/telegram/sign-in", new { apiId = 1, apiHash = Hash, phone = "+973 1234 5678", reason = "read channels" })).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("code", signIn.GetProperty("next").GetString());
        foreach (var (value, next) in new[] { ("00000", "code"), ("11111", "password"), ("hunter2", "done") })
            Assert.Equal(next, (await (await _owner.PostJson("/telegram/sign-in/continue", new { value })).JsonAsync(HttpStatusCode.OK)).GetProperty("next").GetString());
    }

    private Task<HttpResponseMessage> PutCloud(string bucket = "bucket", string url = "https://files.example.com") => _owner.PutAsJsonAsync("/api/v1/admin/telegram/cloud",
        new { accountId = Hash, bucket, accessKeyId = Hash, secretAccessKey = Secret, publicBaseUrl = url, reason = "store copies" });

    private async Task<long> AddAsync(string url = "https://t.me/The_Channel")
    {
        var created = await _owner.PostJson("/sources", new { url, reason = "add channel" });
        var json = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(created.IsSuccessStatusCode, json.ToString());
        Assert.Equal("Telegram", json.GetProperty("format").GetString());
        return json.GetProperty("id").GetInt64();
    }

    private async Task SetAsync(long id, object change)
    {
        var answer = await _owner.PatchAsJsonAsync($"/api/v1/admin/sources/{id}", change);
        Assert.True(answer.IsSuccessStatusCode, await answer.Content.ReadAsStringAsync());
    }

    private Task ApproveAsync(long id) => SetAsync(id, new { status = "Active", rights = "Permitted", rightsEvidence = "The developer's own channel", reason = "approved" });

    /// <summary>One run in which every channel is due, then the fetch the source would get.</summary>
    private async Task SyncAsync(long id)
    {
        Assert.Equal(HttpStatusCode.Accepted, (await _owner.PostJson("/telegram/sync", new { })).StatusCode);
        await _host.Services.GetRequiredService<TelegramSyncService>().RunAsync(CancellationToken.None);
        await FetchAsync(id);
    }

    private async Task<IngestionResult> FetchAsync(long id)
    {
        using var scope = _host.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IngestionService>().RunAsync(id, null, CancellationToken.None);
    }

    /// <summary>What the exports would contain: "bundle version url".</summary>
    private async Task<List<string>> PublicAsync()
    {
        var snapshot = await _host.Services.GetRequiredService<ICatalogReader>().LoadSnapshotAsync(DateTimeOffset.UtcNow, CancellationToken.None);
        return snapshot.Apps.SelectMany(l => l.Versions.Select(v => $"{l.BundleId} {v.Version} {v.DownloadUrl}")).ToList();
    }

    private async Task<Dictionary<string, string>> StatesAsync(long id) =>
        (await (await _owner.Get($"/telegram/channels/{id}/files")).JsonAsync(HttpStatusCode.OK)).EnumerateArray()
        .ToDictionary(f => f.GetProperty("fileName").GetString()!, f => f.GetProperty("state").GetString()!);

    private Task<HttpResponseMessage> JoinAsync(string link) => _owner.PostJson("/telegram/private-channels/join", new { link, reason = "the developer invited us" });

    [MySqlFact]
    public async Task A_private_channel_is_joined_picked_and_keeps_its_files_after_the_account_leaves()
    {
        await SetUpAsync();
        _telegram.Channel.Add(new(5, "a-1.0.ipa", Ipa("com.example.a", "A", "1.0"), "First, see https://t.me/+SecretKey99 for more"));

        var joined = await (await JoinAsync("https://t.me/+SecretKey99")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal("joined", joined.GetProperty("result").GetString());
        Assert.Equal("already-joined", (await (await JoinAsync("https://t.me/+SecretKey99")).JsonAsync(HttpStatusCode.OK)).GetProperty("result").GetString());
        var url = joined.GetProperty("channel").GetProperty("url").GetString()!;
        Assert.Equal("https://t.me/c/501", url);

        var id = await AddAsync(url);
        var picked = (await (await _owner.Get("/telegram/private-channels")).JsonAsync(HttpStatusCode.OK)).EnumerateArray().Single();
        Assert.Equal(("Secret apps", id), (picked.GetProperty("title").GetString(), picked.GetProperty("sourceId").GetInt64()));
        await ApproveAsync(id);
        await SyncAsync(id);
        Assert.Equal(["a-1.0.ipa"], InTelegram());
        var path = await PathAsync("com.example.a");

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var row = await c.QuerySingleAsync<(string? Description, string? Website)>("SELECT Description, Website FROM Sources WHERE Id = @id", new { id });
        Assert.Equal((null, null), row);
        using var visitor = Visitor();
        Assert.DoesNotContain("SecretKey99", await visitor.GetStringAsync("/api/v1/sources/" + id), StringComparison.Ordinal);
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM Versions WHERE Changelog LIKE '%SecretKey99%'"));
        Assert.Equal(1, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AuditLogs WHERE Action = 'telegram.join'"));
        Assert.Equal(0, await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM AuditLogs WHERE CONCAT_WS(' ', Reason, BeforeJson, AfterJson) LIKE '%SecretKey99%'"));

        // Removed from the channel: no updates, but what is there stays, and a file found before is not given up.
        _telegram.Joined.Clear();
        _telegram.Channel.Add(new(6, "a-2.0.ipa", Ipa("com.example.a", "A", "2.0")));
        await SyncAsync(id);
        var channel = (await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK)).GetProperty("channels").EnumerateArray().Single();
        Assert.Equal(TelegramSyncService.NotJoinedMessage, channel.GetProperty("errorMessage").GetString());
        Assert.Equal(FetchOutcome.Unchanged, (await FetchAsync(id)).Outcome);
        Assert.Equal(path, await PathAsync("com.example.a"));
        Assert.Equal(_telegram.Channel[0].Content, await visitor.GetByteArrayAsync(path));

        await JoinAsync("https://t.me/+SecretKey99");
        await SyncAsync(id);
        Assert.Equal(["a-1.0.ipa", "a-2.0.ipa"], InTelegram());
    }

    [MySqlFact]
    public async Task Joining_says_what_stands_in_the_way()
    {
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.Get("/telegram/private-channels")).StatusCode);
        await SetUpAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await JoinAsync("https://t.me/some_app")).StatusCode);
        Assert.Equal(0, _telegram.JoinCalls);

        var asked = await (await JoinAsync("https://t.me/+NeedsAnAdmin")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(("requested", JsonValueKind.Null), (asked.GetProperty("result").GetString(), asked.GetProperty("channel").ValueKind));

        _telegram.JoinFails = new TelegramException("invite_invalid", "expired", permanent: true);
        Assert.Equal(HttpStatusCode.BadRequest, (await JoinAsync("https://t.me/+SecretKey99")).StatusCode);

        // Telegram's wait is kept without asking again, and reading channels goes on.
        _telegram.JoinFails = new TelegramException("telegram_wait", "wait", retryAfter: TimeSpan.FromMinutes(30));
        var calls = _telegram.JoinCalls;
        for (var i = 0; i < 2; i++)
        {
            var refused = await JoinAsync("https://t.me/+SecretKey99");
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            Assert.Contains("30 min", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal(calls + 1, _telegram.JoinCalls);
        Assert.Equal(HttpStatusCode.OK, (await _owner.Get("/telegram/private-channels")).StatusCode);

        using var operatorClient = Client(_host, "oscar", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.Get("/telegram/private-channels")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PostJson("/telegram/private-channels/join", new { link = "https://t.me/+SecretKey99", reason = "let me in" })).StatusCode);
    }

    [MySqlFact]
    public async Task The_highest_versions_are_kept_whatever_was_posted_last()
    {
        await SetUpAsync();
        var id = await AddAsync();
        await ApproveAsync(id);
        var post = 0;
        foreach (var version in new[] { "2.10", "1.0", "2.9", "1.1", "1.2" })
            _telegram.Channel.Add(new(++post, $"a-{version}.ipa", Ipa("com.example.a", "A", version)));
        await SyncAsync(id);
        Assert.Equal(["a-1.2.ipa", "a-2.10.ipa", "a-2.9.ipa"], InTelegram());

        // The same version again replaces the earlier file; a higher one replaces the lowest.
        _telegram.Channel.Add(new(++post, "again-2.9.ipa", Ipa("com.example.a", "A", "2.9", 10)));
        _telegram.Channel.Add(new(++post, "a-3.0.ipa", Ipa("com.example.a", "A", "3.0")));
        await SyncAsync(id);
        Assert.Equal(["a-2.10.ipa", "a-3.0.ipa", "again-2.9.ipa"], InTelegram());
    }

    [MySqlFact]
    public async Task A_wait_keeps_the_place_in_a_channel_and_is_not_an_error()
    {
        await SetUpAsync();
        for (var i = 1; i <= 450; i++) _telegram.Channel.Add(new(i, null, null, "chat"));
        var id = await AddAsync();
        _telegram.PagesUntilWait = 3;
        await SyncAsync(id);
        Assert.Equal([0, 351, 251], _telegram.Asked);
        var page = await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK);
        var channel = page.GetProperty("channels").EnumerateArray().Single();
        Assert.Equal((JsonValueKind.Null, false, 1), (channel.GetProperty("errorMessage").ValueKind, channel.GetProperty("complete").GetBoolean(), page.GetProperty("waits").GetInt32()));

        // The next ordinary run goes on: nobody has to ask for it, and nothing is read twice.
        _telegram.Asked.Clear();
        await _host.Services.GetRequiredService<TelegramSyncService>().RunAsync(CancellationToken.None);
        Assert.Equal([0, 151, 51, 1], _telegram.Asked);
        Assert.True((await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK)).GetProperty("channels").EnumerateArray().Single().GetProperty("complete").GetBoolean());
    }

    [MySqlFact]
    public async Task A_big_channel_is_read_to_the_end_first_and_then_looked_up_again_in_parts()
    {
        await SetUpAsync();
        _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TelegramOptions>>().CurrentValue.FilesBeforeApproval = 0;
        for (var i = 1; i <= 2250; i++) _telegram.Channel.Add(new(i, $"{i}.ipa", BitConverter.GetBytes(i)));
        var id = await AddAsync();
        await SyncAsync(id);
        Assert.Empty(_telegram.Rechecked);

        await SyncAsync(id);
        Assert.Equal(Enumerable.Range(0, 20).Select(i => i * 100 + 1), _telegram.Rechecked);

        // The next looks go on from there, also after a wait.
        _telegram.RechecksUntilWait = 1;
        await SyncAsync(id);
        await SyncAsync(id);
        Assert.Equal([2001, 2101, 2201], _telegram.Rechecked.Skip(20));

        // The pass is over: an hour goes by before the next one.
        await _host.Services.GetRequiredService<TelegramSyncService>().RunAsync(CancellationToken.None);
        Assert.Equal(23, _telegram.Rechecked.Count);
    }

    [MySqlFact]
    public async Task Repeated_waits_lead_to_a_rest_that_alerts_survives_a_restart_and_an_owner_can_end()
    {
        await SetUpAsync();
        for (var i = 1; i <= 450; i++) _telegram.Channel.Add(new(i, null, null, "chat"));
        var id = await AddAsync();
        for (var i = 0; i < 3; i++)
        {
            _telegram.PagesUntilWait = 0;
            await SyncAsync(id);
        }

        var page = await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal((3, JsonValueKind.String), (page.GetProperty("waits").GetInt32(), page.GetProperty("restUntil").ValueKind));
        await SyncAsync(id);
        Assert.Empty(_telegram.Asked);

        var health = _host.Services.GetRequiredService<IPAHub.Infrastructure.Operations.HealthMonitor>();
        Assert.Contains((await health.EvaluateAsync(DateTimeOffset.UtcNow, CancellationToken.None)).Active, c => c.Kind == "telegram_rest");
        var again = new TelegramPace(TimeProvider.System);
        await _host.Services.GetRequiredService<TelegramStore>().LoadPaceAsync(again, CancellationToken.None);
        Assert.False(again.MayRead(new TelegramOptions()));

        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostJson("/telegram/resume", new { reason = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.PostJson("/telegram/resume", new { reason = "Checked the account" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.PostJson("/telegram/resume", new { reason = "Checked the account" })).StatusCode);
        Assert.DoesNotContain((await health.EvaluateAsync(DateTimeOffset.UtcNow, CancellationToken.None)).Active, c => c.Kind == "telegram_rest");
        await SyncAsync(id);
        Assert.NotEmpty(_telegram.Asked);
    }

    [MySqlFact]
    public async Task A_day_s_limits_stop_reading_and_copying()
    {
        await SetUpAsync();
        var options = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TelegramOptions>>().CurrentValue;
        options.MaxCopiesPerDay = 1;
        _telegram.Channel.Add(new(1, "a.ipa", Ipa("com.example.a", "A", "1.0")));
        _telegram.Channel.Add(new(2, "b.ipa", Ipa("com.example.b", "B", "1.0")));
        var id = await AddAsync();
        await ApproveAsync(id);
        await SyncAsync(id);
        Assert.Single(_telegram.CopiedAt);
        Assert.Equal("b.ipa", Assert.Single(_telegram.Kept.Values).Name);

        options.MaxReadsPerDay = 1;
        _telegram.Asked.Clear();
        await SyncAsync(id);
        Assert.Empty(_telegram.Asked);
        var page = await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal((1, 1), (page.GetProperty("copiesToday").GetInt32(), page.GetProperty("maxCopiesPerDay").GetInt32()));
    }

    [MySqlFact]
    public async Task A_limit_in_the_middle_of_many_new_posts_loses_none()
    {
        await SetUpAsync();
        var options = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TelegramOptions>>().CurrentValue;
        for (var i = 1; i <= 10; i++) _telegram.Channel.Add(new(i, null, null, "chat"));
        var id = await AddAsync();
        await SyncAsync(id);
        for (var i = 11; i <= 460; i++) _telegram.Channel.Add(i is 100 or 300 or 460 ? new(i, $"{i}.ipa", [1, 2, 3]) : new(i, null, null, "chat"));

        _telegram.Asked.Clear();
        options.MaxReadsPerDay = _host.Services.GetRequiredService<TelegramPace>().Today.Reads + 2;
        await SyncAsync(id);
        Assert.Equal([0, 361], _telegram.Asked);

        // The rest of them, and then whatever was posted in the meantime.
        _telegram.Channel.Add(new(461, "461.ipa", [1, 2, 3]));
        _telegram.Asked.Clear();
        options.MaxReadsPerDay = 0;
        await SyncAsync(id);
        Assert.Equal([261, 161, 61, 11, 0, 461], _telegram.Asked);
        var page = await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(4, page.GetProperty("channels").EnumerateArray().Single().GetProperty("files").GetInt32());

        _telegram.Asked.Clear();
        await SyncAsync(id);
        Assert.Equal([0], _telegram.Asked);
    }

    [MySqlFact]
    public async Task Before_approval_only_the_newest_files_are_read()
    {
        await SetUpAsync();
        var options = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TelegramOptions>>().CurrentValue;
        options.FilesBeforeApproval = 2;
        for (var i = 1; i <= 4; i++) _telegram.Channel.Add(new(i, $"{i}.ipa", Ipa($"com.example.a{i}", "A", "1.0")));
        var id = await AddAsync();
        await SyncAsync(id);
        await SyncAsync(id);
        Assert.Equal(["4", "3"], await ReadAsync());
        Assert.Equal([3], _telegram.Rechecked);

        await ApproveAsync(id);
        await SyncAsync(id);
        Assert.Equal(["4", "3", "2", "1"], await ReadAsync());

        async Task<string[]> ReadAsync() => (await (await _owner.Get($"/telegram/channels/{id}/files")).JsonAsync(HttpStatusCode.OK)).EnumerateArray()
            .Where(f => f.GetProperty("state").GetString() != "waiting").Select(f => f.GetProperty("messageId").GetInt32().ToString()).ToArray();
    }

    [MySqlFact]
    public async Task There_is_a_pause_between_copies()
    {
        await SetUpAsync();
        var options = _host.Services.GetRequiredService<Microsoft.Extensions.Options.IOptionsMonitor<TelegramOptions>>().CurrentValue;
        (options.Pace, options.PauseSeconds) = ("Fixed", 1);
        _telegram.Channel.Add(new(1, "a.ipa", Ipa("com.example.a", "A", "1.0")));
        _telegram.Channel.Add(new(2, "b.ipa", Ipa("com.example.b", "B", "1.0")));
        var id = await AddAsync();
        await ApproveAsync(id);
        await SyncAsync(id);
        Assert.Equal(2, _telegram.CopiedAt.Count);
        Assert.True(System.Diagnostics.Stopwatch.GetElapsedTime(_telegram.CopiedAt[0], _telegram.CopiedAt[1]) >= TimeSpan.FromMilliseconds(950));

        // Telegram asks to wait during a copy: Smart is slower from then on, and the page says so.
        options.Pace = "Smart";
        _telegram.CopyWaits = true;
        _telegram.Channel.Add(new(3, "c.ipa", Ipa("com.example.c", "C", "1.0")));
        await SyncAsync(id);
        var page = await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK);
        Assert.Equal(("Smart", 6), (page.GetProperty("pace").GetString(), page.GetProperty("pauseSeconds").GetDouble()));
        Assert.Equal(1, page.GetProperty("waits").GetInt32());
    }

    [MySqlFact]
    public async Task The_storage_channel_is_never_a_source()
    {
        await SetUpAsync();
        _telegram.Channel.Add(new(5, "a-1.0.ipa", Ipa("com.example.a", "A", "1.0")));
        var id = await AddAsync();
        await ApproveAsync(id);
        await SyncAsync(id);
        var storage = _telegram.StorageChannels;
        _telegram.Joined.Add(new TelegramJoinedChannel(storage, "Renamed", false));
        Assert.Empty((await (await _owner.Get("/telegram/private-channels")).JsonAsync(HttpStatusCode.OK)).EnumerateArray());

        var wrong = await AddAsync($"https://t.me/c/{storage}");
        await SyncAsync(wrong);
        Assert.Empty(await StatesAsync(wrong));
    }

    [MySqlFact]
    public async Task Nothing_is_stored_before_approval_and_a_takedown_deletes_the_copy()
    {
        await SetUpAsync();
        _telegram.Channel.Add(new(5, "a-1.0.ipa", Ipa("com.example.a", "A", "1.0", 1_500_000), "First"));
        _telegram.Channel.Add(new(6, "notes.zip", [1]));
        _telegram.Channel.Add(new(7, "broken.ipa", [1, 2, 3]));
        _telegram.Channel.Add(new(8, "kept.ipa", Ipa("com.example.p", "P", "1.0"), Protected: true));
        _telegram.Web["https://dl.example.com/b.ipa"] = Ipa("com.example.b", "B", "2.0");
        _telegram.Channel.Add(new(9, null, null, "See", ["https://dl.example.com/b.ipa", "https://t.me/other", "http://dl.example.com/plain.ipa"]));
        var id = await AddAsync();

        await SyncAsync(id);
        Assert.Equal(0, _telegram.StorageChannels);
        Assert.Empty(await PublicAsync());
        Assert.Equal(new Dictionary<string, string> { ["a-1.0.ipa"] = "not-copied", ["broken.ipa"] = "unreadable", ["b.ipa"] = "linked" }, await StatesAsync(id));

        await ApproveAsync(id);
        await SyncAsync(id);
        Assert.Equal(["a-1.0.ipa"], InTelegram());
        var path = await PathAsync("com.example.a");
        Assert.Matches("^/files/[0-9a-f]{32}/a-1\\.0\\.ipa$", path);
        Assert.EndsWith("https://dl.example.com/b.ipa", (await PublicAsync()).Single(l => l.StartsWith("com.example.b", StringComparison.Ordinal)), StringComparison.Ordinal);
        using var visitor = Visitor();
        Assert.Equal(_telegram.Channel[0].Content, await visitor.GetByteArrayAsync(path));

        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var app = await c.ExecuteScalarAsync<long>("SELECT Id FROM Applications WHERE CanonicalBundleId = 'com.example.a'");
        var takedown = await _owner.PostJson("/catalog/moderate", new { targetType = "application", targetId = app, action = "takedown", reason = "asked by the author" });
        Assert.True(takedown.IsSuccessStatusCode, await takedown.Content.ReadAsStringAsync());
        // The link stops at once, before the copy is deleted.
        Assert.Single(_telegram.Kept);
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(path)).StatusCode);
        // A newer version of an app that was taken down is not stored either.
        _telegram.Channel.Add(new(10, "a-1.1.ipa", Ipa("com.example.a", "A", "1.1")));
        await SyncAsync(id);
        Assert.Empty(_telegram.Kept);
        Assert.Equal(["com.example.b 2.0 https://dl.example.com/b.ipa"], await PublicAsync());

        await _owner.PostJson("/catalog/moderate", new { targetType = "application", targetId = app, action = "restore", reason = "a mistake" });
        await SyncAsync(id);
        Assert.Equal(2, _telegram.Kept.Count);
        Assert.Empty(_storage.Files);
        Assert.Equal(3, (await PublicAsync()).Count);
    }

    [MySqlFact]
    public async Task Copies_follow_the_channel_and_the_state_of_the_source()
    {
        await SetUpAsync();
        Assert.Equal(HttpStatusCode.OK, (await PutCloud()).StatusCode);
        for (var i = 1; i <= 230; i++) _telegram.Channel.Add(new(i, null, null, "chat"));
        for (var v = 1; v <= 5; v++) _telegram.Channel[v * 40] = new(v * 40 + 1, $"c-{v}.ipa", Ipa("com.example.c", "C", $"{v}.0"));
        var id = await AddAsync();
        await ApproveAsync(id);
        await PlaceAsync(id, "Cloudflare");
        await SyncAsync(id);
        Assert.Equal(["c-3.ipa", "c-4.ipa", "c-5.ipa"], InCloud());
        Assert.Equal(0, _telegram.StorageChannels);

        // A new version replaces the oldest copy; an app stays when its post is deleted.
        _telegram.Channel.Add(new(300, "c-6.ipa", Ipa("com.example.c", "C", "6.0")));
        _telegram.Channel.RemoveAll(p => p.Name == "c-5.ipa");
        await SyncAsync(id);
        Assert.Equal(["c-4.ipa", "c-5.ipa", "c-6.ipa"], InCloud());
        Assert.Equal(3, (await PublicAsync()).Count(l => l.StartsWith("com.example.c", StringComparison.Ordinal)));

        // Storage that is down: the copy stays known and goes at the next run. A quarantined channel is not read any more.
        _storage.Down = true;
        await SetAsync(id, new { status = "Quarantined", reason = "pirated apps" });
        var opened = _telegram.Opened;
        await _host.Services.GetRequiredService<TelegramSyncService>().RunAsync(CancellationToken.None);
        Assert.Equal(3, _storage.Files.Count);
        Assert.DoesNotContain(await PublicAsync(), l => l.StartsWith("com.example.c", StringComparison.Ordinal));
        _storage.Down = false;
        await _host.Services.GetRequiredService<TelegramSyncService>().RunAsync(CancellationToken.None);
        Assert.Empty(_storage.Files);
        Assert.Equal(opened, _telegram.Opened);
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync("/api/v1/admin/telegram/cloud?reason=stop+it")).StatusCode);
    }

    [MySqlFact]
    public async Task A_file_moves_between_places_and_keeps_its_link()
    {
        await SetUpAsync();
        var content = Ipa("com.example.m", "M", "1.0", 1_500_000);
        _telegram.Channel.Add(new(1, "m.ipa", content));
        var id = await AddAsync();
        await ApproveAsync(id);
        // Cloudflare can be chosen only once it is set up.
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.PutAsJsonAsync($"/api/v1/admin/telegram/channels/{id}/storage", new { storage = "Both", reason = "try it" })).StatusCode);
        await SyncAsync(id);
        var path = await PathAsync("com.example.m");
        using var visitor = Visitor();

        // The original post is deleted: the app stays, and the copy in Telegram feeds the one in Cloudflare.
        _telegram.Channel.Clear();
        _telegram.Channel.Add(new(2, null, null, "chat"));
        Assert.Equal(HttpStatusCode.OK, (await PutCloud()).StatusCode);
        _storage.Down = true;
        await PlaceAsync(id, "Cloudflare");
        await SyncAsync(id);
        // Not there yet, so the old copy still answers.
        Assert.Equal(["m.ipa"], InTelegram());
        Assert.Equal(content, await visitor.GetByteArrayAsync(path));
        _storage.Down = false;
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        await c.ExecuteAsync("UPDATE TelegramFiles SET RetryAt = NULL");

        await PlaceAsync(id, "Both");
        await SyncAsync(id);
        Assert.Equal(["m.ipa"], InTelegram());
        Assert.Equal(content, Assert.Single(_storage.Files).Value);
        var redirect = await visitor.GetAsync(path);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal("https://files.example.com/telegram" + path["/files".Length..], redirect.Headers.Location!.ToString());
        Assert.Contains("no-store", redirect.Headers.CacheControl!.ToString(), StringComparison.Ordinal);

        await PlaceAsync(id, "Cloudflare");
        await SyncAsync(id);
        Assert.Empty(_telegram.Kept);
        Assert.Equal(HttpStatusCode.Redirect, (await visitor.GetAsync(path)).StatusCode);
        Assert.Equal(path, await PathAsync("com.example.m"));

        // Another bucket would lose the copy; new keys for this one are fine.
        Assert.Equal(HttpStatusCode.Conflict, (await PutCloud("other")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutCloud()).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.DeleteAsync("/api/v1/admin/telegram/cloud?reason=stop+it")).StatusCode);

        // Back to Telegram: without the original there is nothing to copy, so the last copy is kept.
        await PlaceAsync(id, null);
        await SyncAsync(id);
        Assert.Single(_storage.Files);
        Assert.Equal(HttpStatusCode.Redirect, (await visitor.GetAsync(path)).StatusCode);
        _telegram.Channel.Add(new(1, "m.ipa", content));
        await c.ExecuteAsync("UPDATE TelegramFiles SET RetryAt = NULL");
        await SyncAsync(id);
        await SyncAsync(id);
        Assert.Empty(_storage.Files);
        Assert.Equal(content, await visitor.GetByteArrayAsync(path));
        Assert.Equal(path, await PathAsync("com.example.m"));
    }

    [MySqlFact]
    public async Task Telegram_answers_when_Cloudflare_does_not()
    {
        await SetUpAsync();
        Assert.Equal(HttpStatusCode.OK, (await PutCloud()).StatusCode);
        var content = Ipa("com.example.f", "F", "1.0", 700_000);
        _telegram.Channel.Add(new(1, "f.ipa", content));
        var id = await AddAsync();
        await ApproveAsync(id);
        await PlaceAsync(id, "Both");
        await SyncAsync(id);
        Assert.Single(_storage.Files);
        _telegram.CloudReachable = false;
        using var visitor = Visitor();
        Assert.Equal(content, await visitor.GetByteArrayAsync(await PathAsync("com.example.f")));
    }

    [MySqlFact]
    public async Task Downloads_can_resume_and_are_limited()
    {
        await SetUpAsync();
        var content = Ipa("com.example.s", "S", "1.0", 5_000_000);
        _telegram.Channel.Add(new(1, "s.ipa", content));
        var id = await AddAsync();
        await ApproveAsync(id);
        await SyncAsync(id);
        var path = await PathAsync("com.example.s");
        using var visitor = Visitor();

        using var head = await visitor.SendAsync(new HttpRequestMessage(HttpMethod.Head, path));
        Assert.Equal((HttpStatusCode.OK, (long?)content.Length, "bytes"), (head.StatusCode, head.Content.Headers.ContentLength, string.Join(' ', head.Headers.AcceptRanges)));
        Assert.Equal("s.ipa", head.Content.Headers.ContentDisposition!.FileName);
        using var ask = new HttpRequestMessage(HttpMethod.Get, path);
        ask.Headers.Range = new(1_000_001, 2_000_000);
        using var part = await visitor.SendAsync(ask);
        Assert.Equal(HttpStatusCode.PartialContent, part.StatusCode);
        Assert.Equal(content[1_000_001..2_000_001], await part.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await visitor.GetAsync(path + "x")).StatusCode);

        // One visitor gets half of the 8 places.
        _telegram.Slow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var open = new List<HttpResponseMessage>();
        for (var i = 0; i < 4; i++) open.Add(await visitor.GetAsync(path, HttpCompletionOption.ResponseHeadersRead));
        Assert.All(open, o => Assert.Equal(HttpStatusCode.OK, o.StatusCode));
        using var refused = await visitor.GetAsync(path);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.NotNull(refused.Headers.RetryAfter);
        _telegram.Slow.SetResult();
        _telegram.Slow = null;
        foreach (var o in open)
        {
            Assert.Equal(content, await o.Content.ReadAsByteArrayAsync());
            o.Dispose();
        }

        var downloads = _host.Services.GetRequiredService<TelegramDownloads>();
        for (var i = 0; i < 100 && downloads.Active > 0; i++) await Task.Delay(20);
        Assert.Equal(0, downloads.Active);
    }

    [MySqlFact]
    public async Task Another_account_gets_its_own_storage_channel()
    {
        await SetUpAsync();
        _telegram.Channel.Add(new(1, "x.ipa", Ipa("com.example.x", "X", "1.0")));
        var id = await AddAsync();
        await ApproveAsync(id);
        await SyncAsync(id);
        var path = await PathAsync("com.example.x");
        _telegram.User = 6;
        await SetUpAsync();
        await SyncAsync(id);
        Assert.Equal(2, _telegram.StorageChannels);
        Assert.Equal(["x.ipa"], InTelegram());
        Assert.Equal(path, await PathAsync("com.example.x"));

        // The same when the channel was deleted, although no new file needs a copy.
        _telegram.StorageDeleted = true;
        await SyncAsync(id);
        Assert.Equal(3, _telegram.StorageChannels);
        Assert.Equal(["x.ipa"], InTelegram());
        Assert.Equal(path, await PathAsync("com.example.x"));
    }

    [MySqlFact]
    public async Task A_download_that_Telegram_refuses_pauses_the_account()
    {
        await SetUpAsync();
        _telegram.Channel.Add(new(1, "w.ipa", Ipa("com.example.w", "W", "1.0")));
        var id = await AddAsync();
        await ApproveAsync(id);
        await SyncAsync(id);
        var path = await PathAsync("com.example.w");
        using var visitor = Visitor();
        _telegram.Fails = new TelegramException("telegram_wait", "Telegram asked to wait 900 seconds.", retryAfter: TimeSpan.FromSeconds(900));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await visitor.GetAsync(path)).StatusCode);
        // Telegram would answer again, but it is left alone for as long as it asked.
        _telegram.Fails = null;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await visitor.GetAsync(path)).StatusCode);
        Assert.Contains("900", (await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK)).GetProperty("account").GetProperty("problem").GetString(), StringComparison.Ordinal);
    }

    [MySqlFact]
    public async Task Problems_are_shown_and_pause_the_account()
    {
        await SetUpAsync();
        _telegram.Channel.Add(new(1, "d.ipa", Ipa("com.example.d", "D", "1.0")));
        var id = await AddAsync();
        await ApproveAsync(id);
        Assert.Equal(FetchErrorCodes.TelegramNotScanned, (await FetchAsync(id)).ErrorCode);
        await SyncAsync(id);
        Assert.Single(_telegram.Kept);

        // Another channel under the same name does not inherit the approval.
        _telegram.ChannelId = 78;
        await SyncAsync(id);
        Assert.Equal(TelegramSyncService.ChannelChanged, (await FetchAsync(id)).ErrorCode);
        _telegram.ChannelId = 77;
        await SyncAsync(id);
        Assert.Null((await FetchAsync(id)).ErrorCode);

        _telegram.Fails = new TelegramException("telegram_wait", "Telegram asked to wait 900 seconds.", retryAfter: TimeSpan.FromSeconds(900));
        await SyncAsync(id);
        var account = (await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK)).GetProperty("account");
        Assert.Contains("900", account.GetProperty("problem").GetString(), StringComparison.Ordinal);
        Assert.True(account.GetProperty("waiting").GetBoolean());
        var opened = _telegram.Opened;
        await SyncAsync(id);
        Assert.Equal(opened, _telegram.Opened);
        Assert.Null((await FetchAsync(id)).ErrorCode);
    }

    [MySqlFact]
    public async Task Secrets_stay_secret_and_only_an_owner_changes_them()
    {
        using var auditor = Client(_host, "adam", "Auditor");
        using var operatorClient = Client(_host, "omar", "Operator");
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PostJson("/telegram/sign-in", new { apiId = 1, apiHash = Hash, phone = "+97312345678", reason = "read channels" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.PostJson("/telegram/sync", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostJson("/telegram/sign-in", new { apiId = 1, apiHash = "short", phone = "+97312345678", reason = "read channels" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await _owner.PostJson("/telegram/sign-in", new { apiId = 1, apiHash = Hash, phone = "+97300000000", reason = "read channels" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.PostJson("/telegram/sign-in/continue", new { value = "11111" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutCloud("wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await PutCloud(url: "https://files.example.com/path")).StatusCode);

        await SetUpAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await operatorClient.PutAsJsonAsync("/api/v1/admin/telegram/channels/1/storage", new { storage = "Telegram", reason = "choose" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await PutCloud()).StatusCode);
        var page = await (await auditor.Get("/telegram")).Content.ReadAsStringAsync();
        Assert.Contains("@reader", page, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, (await auditor.Get("/telegram/account/phone")).StatusCode);
        Assert.Equal("+97312345678", (await (await _owner.Get("/telegram/account/phone")).JsonAsync(HttpStatusCode.OK)).GetProperty("phone").GetString());
        await using var c = await db.Db.OpenAsync(CancellationToken.None);
        var rows = (await c.QueryAsync<byte[]>("SELECT Ciphertext FROM IntegrationSecrets")).Select(Encoding.Latin1.GetString);
        var audits = await c.QueryAsync<string>("SELECT CONCAT(Reason, COALESCE(BeforeJson, ''), COALESCE(AfterJson, '')) FROM AuditLogs WHERE Action LIKE 'telegram.%'");
        var all = string.Join('\n', rows.Concat(audits).Append(page));
        foreach (var secret in new[] { Secret, "session-bytes", "hunter2", "97312345678", "973 1234" }) Assert.DoesNotContain(secret, all, StringComparison.Ordinal);

        Assert.True((await (await _owner.DeleteAsync("/api/v1/admin/telegram/account?reason=not+needed")).JsonAsync(HttpStatusCode.OK)).GetProperty("endedAtTelegram").GetBoolean());
        Assert.Equal(JsonValueKind.Null, (await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK)).GetProperty("account").ValueKind);
    }

    [MySqlFact]
    public async Task An_account_stored_without_its_number_gets_it_once()
    {
        _telegram.PhoneAtSignIn = null;
        await SetUpAsync();
        for (var i = 0; i < 2; i++)
            Assert.Equal("+973 •••• 78", (await (await _owner.Get("/telegram")).JsonAsync(HttpStatusCode.OK)).GetProperty("account").GetProperty("phoneHint").GetString());
        Assert.Equal(1, _telegram.Opened);
    }

    [MySqlFact]
    public async Task A_channel_is_one_source_with_its_own_format()
    {
        var id = await AddAsync("https://t.me/s/One_Channel");
        foreach (var (address, format, expected) in new (string, string?, HttpStatusCode)[]
                 {
                     ("https://telegram.me/one_channel/5", null, HttpStatusCode.Conflict), ("https://t.me/+abcdef", null, HttpStatusCode.BadRequest),
                     ("https://t.me/two_channel", "AltStore", HttpStatusCode.BadRequest), ("https://example.com/repo.json", "Telegram", HttpStatusCode.BadRequest),
                 })
            Assert.Equal(expected, (await _owner.PostJson("/sources", new { url = address, format, reason = "add channel" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await _owner.PatchAsJsonAsync($"/api/v1/admin/sources/{id}", new { format = "AltStore", reason = "try it" })).StatusCode);
    }
}
