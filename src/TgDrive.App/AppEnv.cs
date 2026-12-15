using TgDrive.Core.Crypto;
using TgDrive.Core.Engine;
using TgDrive.Telegram;

namespace TgDrive.App;

internal sealed class AppEnv : IDisposable
{
    public string DataDir { get; }
    public string SecretsPath => Path.Combine(DataDir, "secrets.dpapi");
    public string KeyPath => Path.Combine(DataDir, "key.dpapi");
    public string SessionPath => SessionPathFor(0);
    public string SessionPathFor(int bot) => Path.Combine(DataDir, bot == 0 ? "tg.session" : $"tg-bot{bot + 1}.session");

    public static string DefaultEnvPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "TgDrive-setup.env");
    public string LogPath => Path.Combine(DataDir, "logs", "tgdrive.log");
    public bool Verbose { get; set; } = true;

    private readonly object _logLock = new();
    private FileStream? _lock;

    public AppEnv()
    {
        DataDir = Environment.GetEnvironmentVariable("TGDRIVE_DATA")
                  ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TgDrive");
        Directory.CreateDirectory(Path.Combine(DataDir, "logs"));
    }

    public bool IsConfigured => File.Exists(SecretsPath) && File.Exists(KeyPath);

    public void Log(string msg)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}";
        lock (_logLock)
        {
            File.AppendAllText(LogPath, line + Environment.NewLine);
            if (Verbose) Console.WriteLine(line);
        }
    }

    public void TakeLock()
    {
        try
        {
            _lock = new FileStream(Path.Combine(DataDir, "lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("TgDrive is already running in another window (the drive may be mounted). Stop it first.");
        }
    }

    public Task<TelegramObjectStore> ConnectAsync(CancellationToken ct = default)
    {
        if (!File.Exists(SecretsPath)) throw new InvalidOperationException("Not configured yet: run TgDrive setup");
        var s = TgSecrets.Load(SecretsPath);
        return TelegramObjectStore.ConnectAsync(s, s.BotTokens[0], SessionPath, Log, ct);
    }

    public byte[] LoadKey() => KeyVault.LoadLocal(KeyPath);

    public DriveOptions Options(bool background) => new()
    {
        DataDir = DataDir,
        BackgroundWork = background,
        Log = Log,
    };

    public void Dispose() => _lock?.Dispose();
}
