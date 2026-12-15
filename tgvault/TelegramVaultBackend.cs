using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TgVault;

public sealed class TelegramVaultBackend(BotApi api, AppConfig cfg, ILogger<TelegramVaultBackend> log) : IVaultBackend
{
    public const string Marker = "tgvault-vault";
    private readonly long _chat = cfg.OwnerIds.First();
    private readonly string _statePath = Path.Combine(cfg.DataDir, "vault-message.txt");

    public async Task<VaultDoc?> LoadAsync(CancellationToken ct)
    {
        JsonNode? chat;
        try { chat = await api.CallAsync("getChat", new { chat_id = _chat }, ct); }
        catch (BotApiException e) when (e.Description.Contains("chat not found", StringComparison.OrdinalIgnoreCase))
        {
            throw new VaultUnavailableException("Open the bot chat and press Start first.");
        }

        var pinned = chat?["pinned_message"];
        var caption = pinned?["caption"]?.GetValue<string>() ?? "";
        if (pinned?["document"] is { } document && caption.StartsWith(Marker, StringComparison.Ordinal))
        {
            var bytes = await api.DownloadAsync(document["file_id"]!.GetValue<string>(), ct);
            var doc = JsonSerializer.Deserialize<VaultDoc>(bytes) ?? throw new InvalidDataException("empty vault file");
            File.WriteAllText(_statePath, pinned["message_id"]!.GetValue<long>().ToString());
            DeleteLegacyFiles();
            log.LogInformation("vault v{Version} loaded from Telegram", doc.Version);
            return doc;
        }

        var legacy = Path.Combine(cfg.DataDir, "vault.json");
        if (File.Exists(legacy))
        {
            var doc = JsonSerializer.Deserialize<VaultDoc>(File.ReadAllText(legacy))!;
            await SaveAsync(doc, ct);
            DeleteLegacyFiles();
            log.LogInformation("local vault v{Version} moved to Telegram", doc.Version);
            return doc;
        }
        return null;
    }

    public async Task SaveAsync(VaultDoc doc, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(doc));
        var caption = $"{Marker} v{doc.Version} · {doc.Updated:yyyy-MM-dd HH:mm} UTC\n" +
                      "🔐 Encrypted password vault. Do not delete or unpin this message.";
        var fileName = "vault.json";

        if (long.TryParse(File.Exists(_statePath) ? File.ReadAllText(_statePath) : "", out var messageId))
        {
            try
            {
                var media = JsonSerializer.Serialize(new { type = "document", media = "attach://vault", caption });
                await api.CallWithFileAsync("editMessageMedia", new()
                {
                    ["chat_id"] = _chat.ToString(),
                    ["message_id"] = messageId.ToString(),
                    ["media"] = media,
                }, "vault", fileName, bytes, ct);
                return;
            }
            catch (BotApiException e)
            {
                log.LogWarning("could not edit the vault message ({Msg}); sending a new one", api.Safe(e));
            }
        }

        var sent = await api.CallWithFileAsync("sendDocument", new()
        {
            ["chat_id"] = _chat.ToString(),
            ["caption"] = caption,
            ["disable_notification"] = "true",
        }, "document", fileName, bytes, ct);
        messageId = sent!["message_id"]!.GetValue<long>();
        await PinAsync(messageId, ct);
        File.WriteAllText(_statePath, messageId.ToString());
    }

    private async Task PinAsync(long messageId, CancellationToken ct)
    {
        try { await api.CallAsync("pinChatMessage", new { chat_id = _chat, message_id = messageId, disable_notification = true }, ct); }
        catch (BotApiException e) when (e.Description.Contains("not modified", StringComparison.OrdinalIgnoreCase)) { }
    }

    private void DeleteLegacyFiles()
    {
        var legacy = Path.Combine(cfg.DataDir, "vault.json");
        if (File.Exists(legacy)) File.Delete(legacy);
        var history = Path.Combine(cfg.DataDir, "history");
        if (Directory.Exists(history)) Directory.Delete(history, recursive: true);
    }
}

public sealed class VaultUnavailableException(string message) : Exception(message);
