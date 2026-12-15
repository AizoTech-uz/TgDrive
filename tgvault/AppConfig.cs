namespace TgVault;

public sealed class AppConfig
{
    public required string BotToken { get; init; }
    public required IReadOnlySet<long> OwnerIds { get; init; }
    public required string PublicUrl { get; init; }
    public long? ChannelId { get; init; }
    public required string DataDir { get; init; }
    public bool DevNoAuth { get; init; }
    public string VaultBackend { get; init; } = "telegram";

    public static AppConfig FromEnvironment()
    {
        string Env(string name) => Environment.GetEnvironmentVariable(name)?.Trim() ?? "";

        var token = Env("BOT_TOKEN");
        var tokenFile = Env("BOT_TOKEN_FILE");
        if (token.Length == 0 && tokenFile.Length > 0 && File.Exists(tokenFile)) token = File.ReadAllText(tokenFile).Trim();
        if (token.Length == 0) throw new InvalidOperationException("BOT_TOKEN (or BOT_TOKEN_FILE) is required");

        var owners = Env("OWNER_ID").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(long.Parse).ToHashSet();
        if (owners.Count == 0) throw new InvalidOperationException("OWNER_ID (your numeric Telegram user id) is required");

        var url = Env("PUBLIC_URL").TrimEnd('/');
        if (!url.StartsWith("https://") && Env("DEV_NO_AUTH") != "1")
            throw new InvalidOperationException("PUBLIC_URL must be an https:// address (Telegram requires it)");

        long? channel = null;
        var ch = Env("CHANNEL_ID");
        if (ch.Length > 0)
        {
            var id = long.Parse(ch);
            channel = id < 0 ? id : -1000000000000L - id;
        }

        var dataDir = Env("DATA_DIR");
        if (dataDir.Length == 0) dataDir = "/data";

        return new AppConfig
        {
            BotToken = token,
            OwnerIds = owners,
            PublicUrl = url,
            ChannelId = channel,
            DataDir = dataDir,
            DevNoAuth = Env("DEV_NO_AUTH") == "1",
            VaultBackend = Env("VAULT_BACKEND") == "file" ? "file" : "telegram",
        };
    }
}
