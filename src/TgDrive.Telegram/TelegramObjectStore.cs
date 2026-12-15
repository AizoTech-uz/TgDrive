using System.Collections.Concurrent;
using TgDrive.Core.Crypto;
using TgDrive.Core.Storage;
using TL;
using WTelegram;

namespace TgDrive.Telegram;

public sealed class TelegramObjectStore : IObjectStore, IAsyncDisposable
{
    private const int PartSize = 512 * 1024;
    private const long BigFileThreshold = 10L * 1024 * 1024;
    private const string ManifestHeader = "TGDRIVE-MANIFEST v1\n";

    private readonly Client _client;
    private readonly Action<string>? _log;
    private readonly ConcurrentDictionary<int, Document> _docs = new();
    private readonly ConcurrentDictionary<int, Client> _dcClients = new();
    private readonly SemaphoreSlim _manifestLock = new(1, 1);
    private Channel _channel = null!;
    private int _manifestMsgId;

    public int ParallelUploads { get; init; } = 4;
    public User? Bot { get; private set; }
    public Channel Channel => _channel;

    private TelegramObjectStore(Client client, Action<string>? log)
    {
        _client = client;
        _log = log;
    }

    public static async Task<TelegramObjectStore> ConnectAsync(TgSecrets s, string botToken, string sessionPath, Action<string>? log, CancellationToken ct = default)
    {
        if (!TgSecrets.LooksLikeBotToken(botToken)) throw new FormatException("bot token format is wrong (expected 123456789:ABC...)");
        Helpers.Log = (level, msg) => { if (level >= 3) log?.Invoke("[tg] " + msg); };
        string? Config(string what) => what switch
        {
            "api_id" => s.ApiId.ToString(),
            "api_hash" => s.ApiHash,
            "bot_token" => botToken,
            "session_pathname" => sessionPath,
            "device_model" => "TgDrive",
            "app_version" => "1.0",
            _ => null,
        };
        var client = new Client(Config) { FloodRetryThreshold = 600, MaxAutoReconnects = 1000 };
        var store = new TelegramObjectStore(client, log);
        try
        {
            store.Bot = await client.LoginBotIfNeeded(botToken);
            store._channel = await store.ResolveChannelAsync(s.ChannelId);
        }
        catch
        {
            await store.DisposeAsync();
            throw;
        }
        return store;
    }

    private async Task<Channel> ResolveChannelAsync(long channelId)
    {
        Messages_Chats chats;
        try { chats = await _client.Channels_GetChannels(new InputChannel(channelId, 0)); }
        catch (RpcException ex)
        {
            throw new InvalidOperationException(
                $"{(Bot?.MainUsername is { } u ? "@" + u : "the bot")} cannot see channel {channelId} ({ex.Message}): it is not in this channel yet, or the link is from another chat", ex);
        }
        if (!chats.chats.TryGetValue(channelId, out var chat) || chat is not Channel ch)
            throw new InvalidOperationException($"channel {channelId} not found for the bot");
        var r = ch.admin_rights?.flags ?? 0;
        var need = ChatAdminRights.Flags.post_messages | ChatAdminRights.Flags.edit_messages | ChatAdminRights.Flags.delete_messages;
        if ((r & need) != need)
        {
            var missing = string.Join(", ", new[]
            {
                ((r & ChatAdminRights.Flags.post_messages) == 0, "post messages"),
                ((r & ChatAdminRights.Flags.edit_messages) == 0, "edit messages of others"),
                ((r & ChatAdminRights.Flags.delete_messages) == 0, "delete messages of others"),
            }.Where(x => x.Item1).Select(x => x.Item2));
            var who = Bot?.MainUsername is { } u ? "@" + u : "the bot";
            throw new InvalidOperationException(ch.admin_rights is null
                ? $"{who} is not an administrator of \"{ch.title}\""
                : $"{who} is an administrator of \"{ch.title}\" but lacks: {missing}");
        }
        return ch;
    }

    public async Task<string> UploadAsync(string name, ICipherSource source, IProgress<long>? progress, CancellationToken ct)
    {
        long len = source.CipherLength;
        if (len <= 0) throw new ArgumentException("empty object");
        int totalParts = (int)((len + PartSize - 1) / PartSize);
        bool big = len > BigFileThreshold;
        long fileId = Random.Shared.NextInt64();
        long nextBlock = -1, sent = 0;

        async Task Worker()
        {
            var buf = new byte[BlockCrypto.CipherBlockSize];
            while (true)
            {
                long b = Interlocked.Increment(ref nextBlock);
                if (b >= source.BlockCount) return;
                ct.ThrowIfCancellationRequested();
                int n = source.ReadBlock(b, buf);
                for (int p = 0; p * PartSize < n; p++)
                {
                    int partLen = Math.Min(PartSize, n - p * PartSize);
                    var bytes = buf.AsSpan(p * PartSize, partLen).ToArray();
                    int part = checked((int)(b * (BlockCrypto.CipherBlockSize / PartSize) + p));
                    await RetryAsync(() => big
                        ? _client.Upload_SaveBigFilePart(fileId, part, totalParts, bytes)
                        : _client.Upload_SaveFilePart(fileId, part, bytes), $"upload part {part}/{totalParts}", ct);
                }
                progress?.Report(Interlocked.Add(ref sent, n));
            }
        }

        await Task.WhenAll(Enumerable.Range(0, Math.Max(1, ParallelUploads)).Select(_ => Task.Run(Worker, ct)));

        InputFileBase file = big
            ? new InputFileBig { id = fileId, parts = totalParts, name = name }
            : new InputFile { id = fileId, parts = totalParts, name = name };
        var media = new InputMediaUploadedDocument
        {
            file = file,
            mime_type = "application/octet-stream",
            attributes = [new DocumentAttributeFilename { file_name = name }],
            flags = InputMediaUploadedDocument.Flags.force_file,
        };
        var msg = await RetryAsync(() => _client.SendMessageAsync(_channel, "", media), "send document", ct);
        var doc = (msg.media as MessageMediaDocument)?.document as Document
                  ?? throw new IOException("Telegram did not return a document for the uploaded object");
        if (doc.size != len) throw new IOException($"Telegram stored {doc.size} bytes instead of {len}");
        _docs[msg.id] = doc;
        return "tg:" + msg.id;
    }

    public async Task<byte[]> ReadBlockAsync(string location, long blockIndex, CancellationToken ct)
    {
        int msgId = ParseLocation(location);
        long offset = blockIndex * BlockCrypto.CipherBlockSize;
        for (int attempt = 0; ; attempt++)
        {
            var doc = await GetDocumentAsync(msgId, refresh: attempt > 0, ct);
            if (offset >= doc.size) throw new IOException($"block {blockIndex} is outside of {location}");
            try
            {
                var dc = await ClientForDcAsync(doc.dc_id);
                var res = await RetryAsync(() => dc.Upload_GetFile(doc.ToFileLocation(), offset, BlockCrypto.CipherBlockSize),
                    $"download {location}#{blockIndex}", ct);
                if (res is not Upload_File f) throw new IOException("unexpected CDN redirect");
                long expected = Math.Min(BlockCrypto.CipherBlockSize, doc.size - offset);
                if (f.bytes.Length != expected)
                    throw new IOException($"{location}#{blockIndex}: got {f.bytes.Length} bytes, expected {expected}");
                return f.bytes;
            }
            catch (RpcException ex) when (attempt == 0 && ex.Message.StartsWith("FILE_REFERENCE_"))
            {
            }
        }
    }

    private async Task<Client> ClientForDcAsync(int dcId)
    {
        if (dcId == 0 || dcId == _client.TLConfig?.this_dc) return _client;
        if (_dcClients.TryGetValue(dcId, out var c)) return c;
        c = await _client.GetClientForDC(-dcId, true);
        return _dcClients.GetOrAdd(dcId, c);
    }

    private async Task<Document> GetDocumentAsync(int msgId, bool refresh, CancellationToken ct)
    {
        if (!refresh && _docs.TryGetValue(msgId, out var d)) return d;
        var msgs = await RetryAsync(() => _client.Channels_GetMessages(_channel, new InputMessageID { id = msgId }), "get message", ct);
        var m = msgs.Messages.OfType<Message>().FirstOrDefault(x => x.id == msgId)
                ?? throw new IOException($"message {msgId} is missing from the channel (deleted?)");
        var doc = (m.media as MessageMediaDocument)?.document as Document
                  ?? throw new IOException($"message {msgId} has no document");
        _docs[msgId] = doc;
        return doc;
    }

    public async Task DeleteAsync(IReadOnlyCollection<string> locations, CancellationToken ct)
    {
        var ids = locations.Select(ParseLocation).Distinct().ToArray();
        foreach (var chunk in ids.Chunk(100))
        {
            await RetryAsync(() => _client.Channels_DeleteMessages(_channel, chunk), "delete messages", ct);
            foreach (var id in chunk) _docs.TryRemove(id, out _);
        }
    }

    public async Task<string?> GetManifestAsync(CancellationToken ct)
    {
        await _manifestLock.WaitAsync(ct);
        try
        {
            var full = await RetryAsync(() => _client.Channels_GetFullChannel(_channel), "get channel", ct);
            int pinned = (full.full_chat as ChannelFull)?.pinned_msg_id ?? 0;
            if (pinned == 0) return null;
            var msgs = await RetryAsync(() => _client.Channels_GetMessages(_channel, new InputMessageID { id = pinned }), "get manifest", ct);
            var m = msgs.Messages.OfType<Message>().FirstOrDefault(x => x.id == pinned);
            if (m?.message is not { } text || !text.StartsWith(ManifestHeader)) return null;
            _manifestMsgId = pinned;
            return text[ManifestHeader.Length..];
        }
        finally { _manifestLock.Release(); }
    }

    public async Task SetManifestAsync(string manifestJson, CancellationToken ct)
    {
        var text = ManifestHeader + manifestJson;
        if (text.Length > 4000) throw new InvalidOperationException("manifest is too large for one message");
        await _manifestLock.WaitAsync(ct);
        try
        {
            if (_manifestMsgId != 0)
            {
                try
                {
                    await RetryAsync(() => _client.Messages_EditMessage(_channel, _manifestMsgId, text), "edit manifest", ct);
                    return;
                }
                catch (RpcException ex) when (ex.Message == "MESSAGE_NOT_MODIFIED") { return; }
                catch (RpcException ex) when (ex.Message is "MESSAGE_ID_INVALID" or "MESSAGE_EDIT_TIME_EXPIRED")
                {
                    _log?.Invoke($"manifest message {_manifestMsgId} cannot be edited ({ex.Message}); posting a new one");
                }
            }
            var msg = await RetryAsync(() => _client.SendMessageAsync(_channel, text), "send manifest", ct);
            await RetryAsync(() => _client.Messages_UpdatePinnedMessage(_channel, msg.id, silent: true), "pin manifest", ct);
            int old = _manifestMsgId;
            _manifestMsgId = msg.id;
            if (old != 0)
            {
                try { await _client.Channels_DeleteMessages(_channel, old); } catch (RpcException) { }
            }
        }
        finally { _manifestLock.Release(); }
    }

    private static int ParseLocation(string location) =>
        location.StartsWith("tg:") && int.TryParse(location.AsSpan(3), out var id) && id > 0
            ? id
            : throw new ArgumentException("not a Telegram location: " + location);

    private async Task<T> RetryAsync<T>(Func<Task<T>> op, string what, CancellationToken ct)
    {
        for (int attempt = 1; ; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try { return await op(); }
            catch (Exception ex) when (attempt < 8 && IsTransient(ex) && !ct.IsCancellationRequested)
            {
                var delay = TimeSpan.FromSeconds(Math.Min(60, 1 << attempt));
                _log?.Invoke($"{what}: {ex.Message} - retry {attempt} in {delay.TotalSeconds:0}s");
                await Task.Delay(delay, ct);
            }
        }
    }

    private static bool IsTransient(Exception ex) => ex switch
    {
        RpcException r => r.Code >= 500 || r.Code == 420 || r.Message.Contains("TIMEOUT"),
        WTException => true,
        IOException => true,
        System.Net.Sockets.SocketException => true,
        TimeoutException => true,
        _ => false,
    };

    public async ValueTask DisposeAsync()
    {
        foreach (var c in _dcClients.Values)
            if (!ReferenceEquals(c, _client)) c.Dispose();
        _client.Dispose();
        await Task.CompletedTask;
    }
}
