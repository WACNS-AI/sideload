using System.Globalization;
using TL;
using WTelegram;

namespace IPAHub.Infrastructure.Telegram;

/// <summary><see cref="ITelegramGateway"/> over WTelegramClient. Its log is switched off: it prints what is sent and received.</summary>
public sealed class WTelegramGateway : ITelegramGateway
{
    /// <summary>Waits up to this many seconds are kept without an error.</summary>
    private const int ShortWait = 20;
    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);

    static WTelegramGateway() => Helpers.Log = (_, _) => { };

    public ITelegramSignIn BeginSignIn(int apiId, string apiHash) => new SignIn(apiId, apiHash);

    public async Task<ITelegramReader> OpenAsync(TelegramAccount account, CancellationToken ct)
    {
        var session = new SessionHolder(account.Session);
        Client? client = null;
        try
        {
            client = NewClient(account.ApiId, account.ApiHash, session);
            await CallAsync(() => client.ConnectAsync(), ct);
            // Asks who is signed in: fails when the session was ended from another device.
            // The library's own User property is set only by a sign-in, not by a stored session.
            var self = (await CallAsync(() => client.Users_GetUsers(InputUser.Self), ct)).OfType<User>().FirstOrDefault()
                ?? throw new TelegramException("telegram_signed_out", "Telegram no longer accepts the stored sign-in.", signedOut: true);
            // From here on the reader keeps short waits itself, so that it can count them.
            client.FloodRetryThreshold = 0;
            return new Reader(client, session, self);
        }
        catch (Exception ex)
        {
            if (client is not null) await client.DisposeAsync();
            // The library's own complaint about a session it cannot read.
            if (ex is WTException and not RpcException) throw new TelegramException("telegram_session", "The stored Telegram sign-in cannot be used.", signedOut: true);
            throw;
        }
    }

    public async Task SignOutAsync(TelegramAccount account, CancellationToken ct)
    {
        await using var reader = (Reader)await OpenAsync(account, ct);
        await CallAsync(() => reader.Client.Auth_LogOut(), ct, static () => { });
    }

    private static Client NewClient(int apiId, string apiHash, SessionHolder session) => new(what => what switch
    {
        "api_id" => apiId.ToString(CultureInfo.InvariantCulture),
        "api_hash" => apiHash,
        "device_model" => "Sideload",
        _ => null,
    }, session.Bytes, session.Save) { FloodRetryThreshold = ShortWait, MaxCodePwdAttempts = 5 };

    /// <summary>Runs one call with a time limit and turns Telegram's errors into <see cref="TelegramException"/>.</summary>
    internal static async Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken ct, Action? onWait = null)
    {
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    return await call().WaitAsync(CallTimeout, ct);
                }
                catch (RpcException ex) when (onWait is not null && ex is { Code: 420, X: <= ShortWait } && attempt < 5)
                {
                    onWait();
                    await Task.Delay(TimeSpan.FromSeconds(Math.Max(ex.X, 1)), ct);
                }
            }
        }
        catch (RpcException ex)
        {
            throw Translate(ex);
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or System.Net.Sockets.SocketException)
        {
            throw new TelegramException("telegram_unreachable", "Telegram could not be reached.");
        }
    }

    private static Task CallAsync(Func<Task> call, CancellationToken ct) => CallAsync(async () => { await call(); return 0; }, ct);

    internal static TelegramException Translate(RpcException ex) => ex switch
    {
        { Code: 420 } => new("telegram_wait", $"Telegram asked to wait {ex.X} seconds.", retryAfter: TimeSpan.FromSeconds(Math.Max(ex.X, 30))),
        { Code: 401 } => new("telegram_signed_out", "Telegram no longer accepts the stored sign-in.", signedOut: true),
        { Message: "USERNAME_NOT_OCCUPIED" or "USERNAME_INVALID" } => new("channel_not_found", "There is no public channel with this name.", permanent: true),
        { Message: "INVITE_REQUEST_SENT" } => new("invite_requested", "The channel's admins must accept the account first."),
        { Message: "INVITE_HASH_EXPIRED" or "INVITE_HASH_INVALID" or "INVITE_HASH_EMPTY" } => new("invite_invalid", "This invitation link has expired or is not valid. Ask for a new one.", permanent: true),
        { Message: "CHANNELS_TOO_MUCH" } => new("channels_too_many", "The account has joined as many channels as Telegram allows. Leave one in the Telegram app first.", permanent: true),
        { Message: "USERS_TOO_MUCH" } => new("channel_full", "The channel is full.", permanent: true),
        { Message: "CHANNEL_PRIVATE" or "CHANNEL_INVALID" } => new("channel_private", "The channel is private or no longer available.", permanent: true),
        _ => new("telegram_error", $"Telegram answered {ex.Message}."),
    };

    /// <summary>The latest session the library saved. It saves from its own threads.</summary>
    private sealed class SessionHolder(byte[]? bytes)
    {
        private volatile byte[]? _bytes = bytes;
        public byte[]? Bytes => _bytes;
        public void Save(byte[] value) => _bytes = value.ToArray();
    }

    private sealed class SignIn(int apiId, string apiHash) : ITelegramSignIn
    {
        private readonly SessionHolder _session = new(null);
        private Client? _client;
        private bool _signedIn;

        public async Task<string?> SendAsync(string value, CancellationToken ct)
        {
            _client ??= NewClient(apiId, apiHash, _session);
            var next = await CallAsync(() => _client.Login(value), ct);
            _signedIn = next is null;
            return next;
        }

        public TelegramAccount Account => _signedIn && _client?.User is { } user && _session.Bytes is { } session
            ? new TelegramAccount(apiId, apiHash, user.id, user.MainUsername is { Length: > 0 } name ? "@" + name : $"{user.first_name} {user.last_name}".Trim(), session, user.phone)
            : throw new InvalidOperationException("Not signed in.");

        public ValueTask DisposeAsync() => _client?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    private sealed class Reader(Client client, SessionHolder session, User self) : ITelegramReader
    {
        private int _waits;
        public int Waits => Volatile.Read(ref _waits);

        /// <summary>Short waits are kept here, not in the library, which would not tell about them.</summary>
        private Task<T> CallAsync<T>(Func<Task<T>> call, CancellationToken ct) => WTelegramGateway.CallAsync(call, ct, () => Interlocked.Increment(ref _waits));

        public Client Client => client;
        public byte[] Session => session.Bytes!;
        public string? Phone => self.phone;

        public async Task<TelegramChannelInfo> ResolveAsync(string name, CancellationToken ct)
        {
            var found = await CallAsync(() => client.Contacts_ResolveUsername(name), ct);
            // Only broadcast channels: in a group anyone can post a file.
            if (found.Chat is not Channel channel || !channel.IsChannel)
                throw new TelegramException("not_a_channel", "This name belongs to a person, a bot or a group, not to a channel.", permanent: true);
            return await InfoAsync(channel, name, ct);
        }

        private async Task<TelegramChannelInfo> InfoAsync(Channel channel, string name, CancellationToken ct)
        {
            var full = await CallAsync(() => client.Channels_GetFullChannel(channel), ct);
            // The answer is newer than a remembered channel.
            if (full.chats.GetValueOrDefault(channel.id) is Channel now) channel = now;
            return new TelegramChannelInfo(channel.id, name, channel.title, full.full_chat.About, channel.flags.HasFlag(Channel.Flags.noforwards), new InputPeerChannel(channel.id, channel.access_hash));
        }

        private const string StorageTitle = "Sideload storage";

        /// <summary>The channels the account has joined, as last listed: Telegram opens a private channel only with a key from this list.</summary>
        private volatile IReadOnlyDictionary<long, Channel> _joined = new Dictionary<long, Channel>();

        private async Task<IReadOnlyDictionary<long, Channel>> JoinedAsync(CancellationToken ct)
        {
            var all = await CallAsync(() => client.Messages_GetAllChats(), ct);
            return _joined = all.chats.Values.OfType<Channel>().Where(c => c.IsChannel && c.IsActive).ToDictionary(c => c.id);
        }

        public async Task<TelegramChannelInfo> ResolveJoinedAsync(long id, CancellationToken ct)
        {
            if (_joined.GetValueOrDefault(id) is { } channel || (await JoinedAsync(ct)).TryGetValue(id, out channel)) return await InfoAsync(channel, "", ct);
            throw new TelegramException(TelegramSyncService.NotJoined, TelegramSyncService.NotJoinedMessage);
        }

        public async Task<IReadOnlyList<TelegramJoinedChannel>> PrivateChannelsAsync(CancellationToken ct) =>
            (await JoinedAsync(ct)).Values.Where(c => c.MainUsername is null && !(c.flags.HasFlag(Channel.Flags.creator) && c.title == StorageTitle)).Select(Joined).ToList();

        private static TelegramJoinedChannel Joined(Channel c) => new(c.id, c.title, c.flags.HasFlag(Channel.Flags.noforwards));

        public async Task<TelegramJoin> JoinAsync(string inviteKey, CancellationToken ct)
        {
            var invite = await CallAsync(() => client.Messages_CheckChatInvite(inviteKey), ct);
            // Looked at before joining, so that the account does not end up in a group or a paid channel.
            var (isChannel, isPublic, title) = invite switch
            {
                ChatInvite i => (i.flags.HasFlag(ChatInvite.Flags.broadcast) && !i.flags.HasFlag(ChatInvite.Flags.megagroup), i.flags.HasFlag(ChatInvite.Flags.public_), i.title),
                ChatInviteAlready { chat: { } c } => (c.IsChannel, c.MainUsername is not null, c.Title),
                ChatInvitePeek { chat: { } c } => (c.IsChannel, c.MainUsername is not null, c.Title),
                _ => (false, false, ""),
            };
            if (!isChannel) throw new TelegramException("not_a_channel", "This invitation is for a group, not for a channel.", permanent: true);
            if (isPublic) throw new TelegramException("channel_public", "This channel is public. Add it with its address, such as https://t.me/name; nobody has to join it.", permanent: true);
            if (invite is ChatInvite { subscription_pricing: not null })
                throw new TelegramException("invite_paid", "This invitation costs a subscription. Sideload does not pay for channels.", permanent: true);
            if (invite is ChatInviteAlready { chat: Channel member }) return new TelegramJoin(Joined(member), title, true);
            try
            {
                var joined = await CallAsync(() => client.Messages_ImportChatInvite(inviteKey), ct) is Messages_ChatInviteJoinResultOk ok
                    ? ok.updates.Chats.Values.OfType<Channel>().FirstOrDefault()
                    : throw new TelegramException("invite_check", "Telegram asks for an extra check before this account may join. Join the channel in the Telegram app, then pick it from the list.", permanent: true);
                return joined is null
                    ? throw new TelegramException("telegram_error", "Telegram did not confirm that the account joined. Look at the list of joined channels.")
                    : new TelegramJoin(Joined(joined), title, false);
            }
            catch (TelegramException ex) when (ex.Code == "invite_requested")
            {
                return new TelegramJoin(null, title, false);
            }
        }

        public async Task<IReadOnlyList<TelegramPost>> HistoryAsync(TelegramChannelInfo channel, int before, int after, CancellationToken ct) =>
            Posts(await CallAsync(() => client.Messages_GetHistory((InputPeerChannel)channel.Handle, offset_id: before, limit: 100, min_id: after), ct), channel);

        public async Task<IReadOnlyList<TelegramPost>> PostsAsync(TelegramChannelInfo channel, IReadOnlyCollection<int> ids, CancellationToken ct) =>
            Posts(await CallAsync(() => client.Channels_GetMessages((InputChannel)(InputPeerChannel)channel.Handle, ids.Select(id => (InputMessage)new InputMessageID { id = id }).ToArray()), ct),
                channel);

        public async Task<byte[]> ReadAsync(TelegramChannelInfo channel, TelegramPost post, long offset, int length, CancellationToken ct)
        {
            var document = (Document)post.File!.Handle;
            for (var refreshed = false; ; refreshed = true)
            {
                try
                {
                    var location = document.ToFileLocation();
                    var part = await CallAsync(async () =>
                    {
                        var dc = await client.GetClientForDC(-document.dc_id);
                        // Another data center has a client of its own, which does not take over the setting.
                        dc.FloodRetryThreshold = 0;
                        return await dc.Upload_GetFile(location, offset, length);
                    }, ct);
                    return part is Upload_File file ? file.bytes : throw new TelegramException("telegram_error", "Telegram sent the file in an unknown way.");
                }
                catch (TelegramException ex) when (!refreshed && ex.Message.Contains("FILE_REFERENCE", StringComparison.Ordinal))
                {
                    // The permission to read a file expires after a while; the post gives a new one.
                    var again = (await PostsAsync(channel, [post.Id], ct)).FirstOrDefault(p => p.File?.FileId == post.File.FileId)
                        ?? throw new TelegramException("post_removed", "The post or its file was removed.");
                    document = (Document)again.File!.Handle;
                }
            }
        }

        public async Task<TelegramStorage> CreateStorageAsync(CancellationToken ct)
        {
            var updates = await CallAsync(() => client.Channels_CreateChannel(StorageTitle, "App files that Sideload offers. Deleting a post here removes the file from Sideload.",
                broadcast: true), ct);
            var channel = updates.Chats.Values.OfType<Channel>().FirstOrDefault() ?? throw new TelegramException("telegram_error", "Telegram did not create the storage channel.");
            return new TelegramStorage(self.id, channel.id, channel.access_hash);
        }

        public async Task<bool> StorageExistsAsync(TelegramStorage storage, CancellationToken ct)
        {
            try
            {
                var found = await CallAsync(() => client.Channels_GetChannels(new InputChannel(storage.ChannelId, storage.AccessHash)), ct);
                return found.chats.Values.OfType<Channel>().Any(c => c.IsActive);
            }
            catch (TelegramException ex) when (ex.Code == "channel_private")
            {
                return false;
            }
        }

        public TelegramChannelInfo StorageChannel(TelegramStorage storage) =>
            new(storage.ChannelId, "", "", null, false, new InputPeerChannel(storage.ChannelId, storage.AccessHash));

        public async Task<int> CopyAsync(TelegramChannelInfo from, TelegramPost post, TelegramStorage storage, CancellationToken ct)
        {
            var updates = await CallAsync(() => client.Messages_ForwardMessages((InputPeerChannel)from.Handle, [post.Id], [Helpers.RandomLong()],
                new InputPeerChannel(storage.ChannelId, storage.AccessHash), silent: true, drop_author: true, drop_media_captions: true), ct);
            return updates.UpdateList.OfType<UpdateNewMessage>().Select(u => u.message).OfType<Message>()
                .FirstOrDefault(m => m.media is MessageMediaDocument { document: Document d } && d.id == post.File!.FileId)?.id
                ?? throw new TelegramException("telegram_error", "Telegram did not confirm the copy.");
        }

        public Task DeleteAsync(TelegramStorage storage, int postId, CancellationToken ct) =>
            CallAsync(() => client.Channels_DeleteMessages(new InputChannel(storage.ChannelId, storage.AccessHash), postId), ct);

        private static List<TelegramPost> Posts(Messages_MessagesBase messages, TelegramChannelInfo channel) =>
            messages.Messages.OfType<Message>().Select(m => new TelegramPost(m.id, new DateTimeOffset(DateTime.SpecifyKind(m.date, DateTimeKind.Utc)),
                m.message, channel.ProtectedContent || m.flags.HasFlag(Message.Flags.noforwards),
                m.media is MessageMediaDocument { document: Document d } ? new TelegramUpload(d.id, d.Filename ?? "", d.size, d) : null,
                Links(m))).ToList();

        private static List<string> Links(Message m)
        {
            var links = new List<string>();
            foreach (var e in m.entities ?? [])
            {
                if (e is MessageEntityTextUrl text) links.Add(text.url);
                else if (e is MessageEntityUrl && e.offset >= 0 && e.length > 0 && e.offset + e.length <= m.message.Length) links.Add(m.message.Substring(e.offset, e.length));
            }

            if (m.reply_markup is ReplyInlineMarkup markup) links.AddRange(markup.rows.SelectMany(r => r.buttons).Select(b => b.type).OfType<InlineButtonTypeUrl>().Select(t => t.url));
            return links;
        }

        public ValueTask DisposeAsync() => client.DisposeAsync();
    }
}
