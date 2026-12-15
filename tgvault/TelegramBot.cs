using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TgVault;

public sealed class TelegramBot(AppConfig cfg, BotApi api, VaultStore store, ILogger<TelegramBot> log) : BackgroundService
{
    private static readonly string[] Commands = ["/password", "/parol"];
    private string _username = "";
    private readonly string _statePath = Path.Combine(cfg.DataDir, "bot-state.json");

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var me = await api.CallAsync("getMe", new { }, ct);
                _username = me!["username"]!.GetValue<string>();
                await api.CallAsync("setMyCommands", new { commands = new[] { new { command = "password", description = "Open the password vault" } } }, ct);
                await api.CallAsync("setChatMenuButton", new
                {
                    menu_button = new { type = "web_app", text = "🔐 Vault", web_app = new { url = cfg.PublicUrl } },
                }, ct);
                log.LogInformation("bot @{User} ready, mini app {Url}", _username, cfg.PublicUrl);
                break;
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("bot start failed: {Msg}; retry in 15 s", api.Safe(e));
                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
        }

        long offset = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var updates = await api.CallAsync("getUpdates", new
                {
                    offset,
                    timeout = 50,
                    allowed_updates = new[] { "message", "channel_post" },
                }, ct);
                foreach (var u in updates!.AsArray())
                {
                    offset = u!["update_id"]!.GetValue<long>() + 1;
                    try { await HandleAsync(u, ct); }
                    catch (Exception e) when (!ct.IsCancellationRequested) { log.LogWarning("update failed: {Msg}", api.Safe(e)); }
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                log.LogWarning("getUpdates failed: {Msg}", api.Safe(e));
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
            }
        }
    }

    private bool IsCommand(string text) =>
        Commands.Any(c => text.Equals(c, StringComparison.OrdinalIgnoreCase) ||
                          text.Equals($"{c}@{_username}", StringComparison.OrdinalIgnoreCase));

    private async Task HandleAsync(JsonNode u, CancellationToken ct)
    {
        if (u["message"] is { } m && m["chat"]?["type"]?.GetValue<string>() == "private")
        {
            if (m["text"] is null || m["from"]?["is_bot"]?.GetValue<bool>() == true) return;
            long chatId = m["chat"]!["id"]!.GetValue<long>();
            long fromId = m["from"]?["id"]?.GetValue<long>() ?? 0;
            var text = m["text"]!.GetValue<string>().Trim();
            if (!cfg.OwnerIds.Contains(fromId))
            {
                log.LogWarning("message from a stranger ({Id}) ignored", fromId);
                await api.CallAsync("sendMessage", new { chat_id = chatId, text = "This is a private bot." }, ct);
                return;
            }
            if (text.StartsWith("/start") || IsCommand(text))
                await api.CallAsync("sendMessage", new
                {
                    chat_id = chatId,
                    text = "🔐 Password vault. Tap the button to open it.",
                    reply_markup = new { inline_keyboard = new[] { new[] { new { text = "🔐 Open vault", web_app = new { url = cfg.PublicUrl } } } } },
                }, ct);
            return;
        }

        if (u["channel_post"] is { } p)
        {
            long chatId = p["chat"]!["id"]!.GetValue<long>();
            var text = (p["text"]?.GetValue<string>() ?? "").Trim();
            if (!IsCommand(text) || (cfg.ChannelId is long want && chatId != want)) return;

            try { await api.CallAsync("deleteMessage", new { chat_id = chatId, message_id = p["message_id"]!.GetValue<long>() }, ct); }
            catch (Exception e) { log.LogInformation("could not delete the command: {Msg}", api.Safe(e)); }

            var state = LoadState();
            if (state.TryGetValue("channel_post", out var oldId))
            {
                try { await api.CallAsync("deleteMessage", new { chat_id = chatId, message_id = oldId }, ct); }
                catch (Exception) {  }
            }
            var sent = await api.CallAsync("sendMessage", new
            {
                chat_id = chatId,
                text = "🔐 Password vault",
                reply_markup = new { inline_keyboard = new[] { new[] { new { text = "🔐 Open vault", url = $"https://t.me/{_username}?startapp=vault" } } } },
            }, ct);
            state["channel_post"] = sent!["message_id"]!.GetValue<long>();
            SaveState(state);
        }
    }

    public async Task SendBackupAsync(CancellationToken ct)
    {
        var doc = await store.GetAsync(ct) ?? throw new InvalidOperationException("vault is empty");
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc));
        foreach (var owner in cfg.OwnerIds)
            await api.CallWithFileAsync("sendDocument", new()
            {
                ["chat_id"] = owner.ToString(),
                ["caption"] = $"🔐 Vault backup (v{doc.Version}, {doc.Updated:yyyy-MM-dd HH:mm} UTC). Encrypted — opens only with the master password.",
            }, "document", $"vault-backup-v{doc.Version}.json", bytes, ct);
    }

    private Dictionary<string, long> LoadState()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(_statePath)) ?? []; }
        catch (Exception) { return []; }
    }

    private void SaveState(Dictionary<string, long> s) => File.WriteAllText(_statePath, JsonSerializer.Serialize(s));
}
