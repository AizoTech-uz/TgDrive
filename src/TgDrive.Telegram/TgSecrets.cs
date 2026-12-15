using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TgDrive.Telegram;

public sealed class TgSecrets
{
    [JsonPropertyName("api_id")] public int ApiId { get; set; }
    [JsonPropertyName("api_hash")] public string ApiHash { get; set; } = "";
    [JsonPropertyName("bot_tokens")] public List<string> BotTokens { get; set; } = [];

    public static bool LooksLikeBotToken(string t) =>
        System.Text.RegularExpressions.Regex.IsMatch(t, @"^\d{5,}:[A-Za-z0-9_-]{30,}$");
    [JsonPropertyName("channel_id")] public long ChannelId { get; set; }

    private static readonly byte[] Entropy = "tgdrive/secrets/v1"u8.ToArray();

    public void Save(string path)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(this);
        File.WriteAllBytes(path, ProtectedData.Protect(json, Entropy, DataProtectionScope.CurrentUser));
        CryptographicOperations.ZeroMemory(json);
    }

    public static TgSecrets Load(string path) =>
        JsonSerializer.Deserialize<TgSecrets>(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser))
        ?? throw new InvalidDataException("bad secrets file");

    public static long ParseChannelId(string text)
    {
        text = text.Trim();
        var m = System.Text.RegularExpressions.Regex.Match(text, @"t\.me/c/(\d+)");
        if (m.Success) return long.Parse(m.Groups[1].Value);
        if (text.StartsWith("-100")) text = text[4..];
        if (long.TryParse(text.TrimStart('-'), out var id) && id > 0) return id;
        throw new FormatException("expected a channel id or a t.me/c/... link");
    }
}
