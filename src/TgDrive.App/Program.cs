using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Fsp;
using TgDrive.App;
using TgDrive.Core.Crypto;
using TgDrive.Core.Engine;
using TgDrive.Core.Meta;
using TgDrive.Core.Storage;
using TgDrive.Telegram;

Console.OutputEncoding = Encoding.UTF8;
const string StopEventName = @"Local\TgDrive-stop";
using var env = new AppEnv();
var cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
try
{
    return cmd switch
    {
        "setup" => await Setup(),
        "env-template" => EnvTemplate(args.Length > 1 ? args[1] : AppEnv.DefaultEnvPath),
        "import-env" => await ImportEnv(args.Length > 1 ? args[1] : AppEnv.DefaultEnvPath),
        "selftest" => await SelfTest(),
        "status" => await WithEngine(Status),
        "ls" => await WithEngine(e => Ls(e, args.Length > 1 ? args[1] : "\\")),
        "put" => await WithEngine(e => Put(e, args[1], args.Length > 2 ? args[2] : "\\")),
        "get" => await WithEngine(e => Get(e, args[1], args[2])),
        "sync" => await WithEngine(async e => { await e.SyncAsync(); return 0; }),
        "rm" => await WithEngine(e =>
        {
            var n = e.Resolve(args[1]) ?? throw new FsException(FsError.NotFound, "not found: " + args[1]);
            e.Delete(n.Id);
            Console.WriteLine("O'chirildi: " + args[1]);
            return Task.FromResult(0);
        }),
        "get-fresh" => await WithEngine(e => { e.ClearCache(disk: true); return Get(e, args[1], args[2]); }),
        "mount" => await Mount(args.Length > 1 ? args[1] : "T:"),
        "unmount" => await Unmount(),
        _ => Help(),
    };
}
catch (Exception ex)
{
    env.Verbose = true;
    env.Log($"ERROR: {(ex is TL.RpcException ? "Telegram: " : "")}{ex.Message}");
    return 1;
}

int Help()
{
    Console.WriteLine("""
        TgDrive - a private Telegram channel as a Windows drive

          TgDrive setup                  enter Telegram settings, create or attach the drive (interactive)
          TgDrive env-template [file]    write a settings template (default %USERPROFILE%\TgDrive-setup.env)
          TgDrive import-env [file]      import that file (it is wiped afterwards)
          TgDrive selftest               Telegram upload/download test (measures speed)
          TgDrive mount [T:]             mount the drive (stop: Ctrl+C or TgDrive unmount)
          TgDrive unmount                unmount a running drive
          TgDrive status                 status
          TgDrive ls [\dir]              list
          TgDrive put <file> [\dir]      upload a file
          TgDrive get <\file> <dest>     download a file
          TgDrive get-fresh <\file> <dest>   same, bypassing the local cache
          TgDrive rm <\path>             delete
          TgDrive sync                   upload everything pending now
        """);
    Console.WriteLine($"  Data folder: {env.DataDir}");
    return 0;
}

async Task<int> Setup()
{
    env.TakeLock();
    Console.WriteLine("=== TgDrive setup ===");
    Console.WriteLine("You need: api_id/api_hash from my.telegram.org, a bot token from @BotFather, a private channel where the bot is an admin.\n");
    var s = new TgSecrets
    {
        ApiId = int.Parse(Ask("api_id: ")),
        ApiHash = AskSecret("api_hash (hidden): "),
        BotTokens = [AskSecret("bot token (hidden): ")],
        ChannelId = TgSecrets.ParseChannelId(Ask("channel (post link t.me/c/... or id): ")),
    };

    Console.WriteLine("\nConnecting to Telegram...");
    TryDelete(env.SessionPath);
    await using var store = await TelegramObjectStore.ConnectAsync(s, s.BotTokens[0], env.SessionPath, env.Log);
    Console.WriteLine($"Bot: @{store.Bot?.MainUsername}   Channel: \"{store.Channel.title}\" - rights OK.");

    byte[] master;
    var manifest = Manifest.Parse(await store.GetManifestAsync(default));
    if (manifest is null)
    {
        Console.WriteLine("""

            The channel is empty - a NEW drive will be created.
            Choose a RECOVERY PASSWORD. It protects the encryption key:
            on a new or rebuilt PC the drive opens only with this password.
            If you forget it, nobody (not even you) can recover the data. Write it down!
            """);
        string pass;
        while (true)
        {
            pass = AskSecret("Recovery password (at least 10 characters): ");
            if (pass.Length < 10) { Console.WriteLine("Too short."); continue; }
            if (AskSecret("Once more: ") != pass) { Console.WriteLine("Does not match."); continue; }
            break;
        }
        master = KeyVault.NewMasterKey();
        Console.WriteLine("Creating the key...");
        await DriveEngine.InitializeAsync(store, master, pass);
        Console.WriteLine("Drive created.");
    }
    else
    {
        Console.WriteLine("\nAn existing drive was found in the channel - attaching.");
        while (true)
        {
            var pass = AskSecret("Recovery password: ");
            try { master = KeyVault.Unwrap(manifest.Key!, pass); break; }
            catch (CryptographicException) { Console.WriteLine("Wrong password."); }
        }
        if (Manifest.ComputeKeyCheck(master) != manifest.KeyCheck) throw new CryptographicException("the key does not match this drive");
        if (File.Exists(Path.Combine(env.DataDir, "meta.db")))
            Console.WriteLine("Note: a local database exists; if it belongs to another drive, delete it and run again.");
    }
    KeyVault.SaveLocal(env.KeyPath, master);
    s.Save(env.SecretsPath);
    CryptographicOperations.ZeroMemory(master);
    Console.WriteLine($"\nDone. Settings (DPAPI-encrypted): {env.DataDir}");
    Console.WriteLine("Next: TgDrive selftest, then TgDrive mount");
    return 0;
}

int EnvTemplate(string path)
{
    if (File.Exists(path)) { Console.WriteLine("File already exists: " + path); return 0; }
    File.WriteAllText(path, """
        # TgDrive settings.
        # Write each value after "=" without quotes, save the file, then run: TgDrive import-env
        # The file is wiped after import; the settings stay on this PC encrypted with DPAPI.

        # my.telegram.org -> API development tools
        API_ID=
        API_HASH=

        # @BotFather tokens (format 123456789:ABC...).
        # Every bot must be a channel ADMIN with the rights to post, edit and delete messages.
        BOT_TOKEN_1=
        BOT_TOKEN_2=

        # Channel: a link to any post in the channel (https://t.me/c/1234567890/2) or the channel id
        CHANNEL=

        # Recovery password (at least 10 characters). On a new PC only this password opens the drive.
        # IF YOU FORGET IT, NOBODY CAN RECOVER THE DATA - write it down on paper.
        RECOVERY_PASSWORD=
        """ + Environment.NewLine, new UTF8Encoding(false));
    Console.WriteLine("Created: " + path);
    return 0;
}

async Task<int> ImportEnv(string path)
{
    if (!File.Exists(path)) throw new InvalidOperationException("file not found: " + path);
    var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var raw in File.ReadAllLines(path))
    {
        var line = raw.Trim().TrimStart('﻿');
        if (line.Length == 0 || line.StartsWith('#')) continue;
        int eq = line.IndexOf('=');
        if (eq <= 0) continue;
        var v = line[(eq + 1)..].Trim().Trim('"', '\'');
        if (v.Length > 0) kv[line[..eq].Trim()] = v;
    }
    var missing = new[] { "API_ID", "API_HASH", "BOT_TOKEN_1", "CHANNEL", "RECOVERY_PASSWORD" }.Where(k => !kv.ContainsKey(k)).ToList();
    if (missing.Count > 0) throw new InvalidOperationException("not filled in: " + string.Join(", ", missing));
    if (!int.TryParse(kv["API_ID"], out var apiId)) throw new FormatException("API_ID must be a number");
    if (!System.Text.RegularExpressions.Regex.IsMatch(kv["API_HASH"], "^[0-9a-fA-F]{32}$"))
        throw new FormatException("API_HASH must be 32 hex characters (0-9, a-f)");
    var tokens = kv.Where(p => p.Key.StartsWith("BOT_TOKEN_", StringComparison.OrdinalIgnoreCase))
        .OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase).Select(p => p.Value).ToList();
    for (int i = 0; i < tokens.Count; i++)
        if (!TgSecrets.LooksLikeBotToken(tokens[i])) throw new FormatException($"bot token {i + 1} has a wrong format (expected 123456789:ABC...)");
    if (tokens.Distinct().Count() != tokens.Count) throw new FormatException("the bot tokens are identical");
    var pass = kv["RECOVERY_PASSWORD"];
    var s = new TgSecrets { ApiId = apiId, ApiHash = kv["API_HASH"], BotTokens = tokens, ChannelId = TgSecrets.ParseChannelId(kv["CHANNEL"]) };

    env.TakeLock();
    env.Verbose = false;
    Console.WriteLine($"Checking {tokens.Count} bot(s) (channel id {s.ChannelId})...");
    TelegramObjectStore? store = null;
    int failed = 0;
    for (int i = 0; i < tokens.Count; i++)
    {
        TryDelete(env.SessionPathFor(i));
        try
        {
            var st = await TelegramObjectStore.ConnectAsync(s, tokens[i], env.SessionPathFor(i), env.Log);
            Console.WriteLine($"  OK    bot {i + 1} @{st.Bot?.MainUsername}: channel \"{st.Channel.title}\", rights OK");
            if (i == 0) store = st; else await st.DisposeAsync();
        }
        catch (Exception ex)
        {
            failed++;
            Console.WriteLine($"  ERROR bot {i + 1}: {ex.Message}");
        }
    }
    if (failed > 0 || store is null)
    {
        if (store is not null) await store.DisposeAsync();
        throw new InvalidOperationException($"{failed} bot(s) have a problem - fix the above (the settings file was kept)");
    }
    await using var storeScope = store;

    byte[] master;
    var manifest = Manifest.Parse(await store.GetManifestAsync(default));
    if (manifest is null)
    {
        if (pass.Length < 10) throw new FormatException("RECOVERY_PASSWORD must be at least 10 characters");
        master = KeyVault.NewMasterKey();
        await DriveEngine.InitializeAsync(store, master, pass);
        Console.WriteLine("The channel was empty: a NEW drive was created (manifest pinned in the channel).");
    }
    else
    {
        try { master = KeyVault.Unwrap(manifest.Key!, pass); }
        catch (CryptographicException) { throw new CryptographicException("the channel has a drive, but RECOVERY_PASSWORD does not match it"); }
        if (Manifest.ComputeKeyCheck(master) != manifest.KeyCheck) throw new CryptographicException("the key does not match this drive");
        Console.WriteLine("Attached to the existing drive in the channel.");
    }
    KeyVault.SaveLocal(env.KeyPath, master);
    s.Save(env.SecretsPath);
    CryptographicOperations.ZeroMemory(master);

    var len = new System.IO.FileInfo(path).Length;
    using (var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
    {
        f.Write(new byte[len]);
        f.Flush(flushToDisk: true);
    }
    File.Delete(path);
    Console.WriteLine($"Settings saved encrypted ({env.DataDir}); the plaintext file was wiped.");
    return 0;
}

string Ask(string prompt)
{
    Console.Write(prompt);
    return (Console.ReadLine() ?? throw new InvalidOperationException("input closed")).Trim();
}

string AskSecret(string prompt)
{
    Console.Write(prompt);
    if (Console.IsInputRedirected) return (Console.ReadLine() ?? "").Trim();
    var sb = new StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) { sb.Length--; Console.Write("\b \b"); } continue; }
        if (k.KeyChar != '\0') { sb.Append(k.KeyChar); Console.Write('*'); }
    }
    Console.WriteLine();
    return sb.ToString().Trim();
}

async Task<int> SelfTest()
{
    await using var store = await env.ConnectAsync();
    Console.WriteLine($"Bot @{store.Bot?.MainUsername}, channel \"{store.Channel.title}\"");
    var key = KeyVault.NewMasterKey();
    var salt = BlockCrypto.NewSalt();
    var data = RandomNumberGenerator.GetBytes(12 * 1024 * 1024 + 4321);
    var sw = Stopwatch.StartNew();
    var loc = await store.UploadAsync("selftest.bin", new EncryptedSource(key, salt, new MemorySource(data)), null, default);
    double up = sw.Elapsed.TotalSeconds;
    Console.WriteLine($"Uploaded: {data.Length / 1e6:0.0} MB, {up:0.0}s ({data.Length / 1e6 / up:0.00} MB/s) -> {loc}");

    sw.Restart();
    var back = new byte[data.Length];
    var blocks = Enumerable.Range(0, (int)BlockCrypto.BlockCount(data.Length)).ToArray();
    await Parallel.ForEachAsync(blocks, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (b, ct) =>
    {
        var cipher = await store.ReadBlockAsync(loc, b, ct);
        BlockCrypto.DecryptBlock(key, salt, b, cipher, back.AsSpan(b * BlockCrypto.PlainBlockSize));
    });
    double down = sw.Elapsed.TotalSeconds;
    bool same = data.AsSpan().SequenceEqual(back);
    Console.WriteLine($"Downloaded: {down:0.0}s ({data.Length / 1e6 / down:0.00} MB/s), match: {(same ? "YES" : "NO!")}");

    await store.DeleteAsync([loc], default);
    Console.WriteLine("Test file deleted from the channel.");
    return same ? 0 : 2;
}

async Task<int> WithEngine(Func<DriveEngine, Task<int>> action)
{
    if (!env.IsConfigured) throw new InvalidOperationException("Not configured yet: run TgDrive setup");
    env.TakeLock();
    await using var store = await env.ConnectAsync();
    await using var engine = await DriveEngine.OpenAsync(env.Options(background: false), store, env.LoadKey());
    int rc = await action(engine);
    await engine.SyncAsync();
    return rc;
}

Task<int> Status(DriveEngine e)
{
    var s = e.GetStatus();
    Console.WriteLine($"Files: {s.Files:N0}, folders: {s.Dirs:N0}, size: {s.Bytes / 1e6:N1} MB");
    Console.WriteLine($"Waiting to upload: {s.PendingFiles} file(s), {s.PendingBytes / 1e6:N1} MB");
    Console.WriteLine($"Cache: {s.CacheBytes / 1e6:N1} MB; last metadata backup: {s.LastBackupUtc?.ToLocalTime():yyyy-MM-dd HH:mm}");
    if (s.LastError is not null) Console.WriteLine("Last error: " + s.LastError);
    return Task.FromResult(0);
}

Task<int> Ls(DriveEngine e, string path)
{
    var n = e.Resolve(path) ?? throw new FsException(FsError.NotFound, "not found: " + path);
    foreach (var c in n.IsDir ? e.List(n.Id) : [n])
        Console.WriteLine($"{(c.IsDir ? "<DIR>" : c.Size.ToString("N0")),15}  {DateTime.FromFileTimeUtc(c.MTime).ToLocalTime():yyyy-MM-dd HH:mm}  {c.Name}");
    return Task.FromResult(0);
}

async Task<int> Put(DriveEngine e, string local, string remoteDir)
{
    var dir = e.Resolve(remoteDir) ?? throw new FsException(FsError.NotFound, "folder not found: " + remoteDir);
    var name = Path.GetFileName(local);
    var node = e.Lookup(dir.Id, name) ?? e.Create(dir.Id, name, isDir: false, 0x20);
    e.OpenWrite(node.Id);
    e.SetSize(node.Id, 0);
    var buf = new byte[1 << 20];
    long off = 0;
    await using (var f = File.OpenRead(local))
    {
        int n;
        while ((n = await f.ReadAsync(buf)) > 0) { e.Write(node.Id, off, buf.AsSpan(0, n)); off += n; }
    }
    e.CloseWrite(node.Id);
    Console.WriteLine($"{name}: {off:N0} bytes, uploading to Telegram...");
    var sw = Stopwatch.StartNew();
    await e.SyncAsync();
    Console.WriteLine($"Done ({sw.Elapsed.TotalSeconds:0.0}s).");
    return 0;
}

async Task<int> Get(DriveEngine e, string remote, string local)
{
    var n = e.Resolve(remote) ?? throw new FsException(FsError.NotFound, "not found: " + remote);
    if (Directory.Exists(local)) local = Path.Combine(local, n.Name);
    var buf = new byte[1 << 20];
    await using var f = File.Create(local);
    for (long off = 0; off < n.Size;)
    {
        int r = e.Read(n.Id, off, buf);
        await f.WriteAsync(buf.AsMemory(0, r));
        off += r;
    }
    Console.WriteLine($"{local}: {n.Size:N0} bytes");
    return 0;
}

async Task<int> Mount(string mountPoint)
{
    if (!env.IsConfigured) throw new InvalidOperationException("Not configured yet: run TgDrive setup");
    if (mountPoint.Length == 1) mountPoint += ":";
    env.TakeLock();
    await using var store = await env.ConnectAsync();
    await using var engine = await DriveEngine.OpenAsync(env.Options(background: true), store, env.LoadKey());
    var fs = new TgFileSystem(engine, "Telegram", env.Log);
    FileSystemHost host;
    try { host = new FileSystemHost(fs); }
    catch (Exception ex) when (ex is DllNotFoundException or TypeInitializationException)
    {
        throw new InvalidOperationException("WinFsp is not installed (https://winfsp.dev).");
    }
    int st = host.Mount(mountPoint, null, false, 0);
    if (st != 0) throw new InvalidOperationException($"could not mount {mountPoint}, NTSTATUS 0x{st:X8}");
    env.Log($"{mountPoint} mounted. Press Ctrl+C to stop.");

    var done = new TaskCompletionSource();
    Console.CancelKeyPress += (_, a) => { a.Cancel = true; done.TrySetResult(); };
    AppDomain.CurrentDomain.ProcessExit += (_, _) => done.TrySetResult();
    using var stopEvent = new EventWaitHandle(false, EventResetMode.ManualReset, StopEventName);
    stopEvent.Reset();
    _ = Task.Run(() => { stopEvent.WaitOne(); done.TrySetResult(); });
    await done.Task;

    env.Log("Unmounting...");
    host.Unmount();
    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    try { await engine.SyncAsync(cts.Token); }
    catch (OperationCanceledException) { env.Log("Some files are not uploaded yet - they continue on the next mount."); }
    return 0;
}

async Task<int> Unmount()
{
    if (!EventWaitHandle.TryOpenExisting(StopEventName, out var ev))
    {
        Console.WriteLine("The drive is not mounted.");
        return 0;
    }
    using (ev) ev.Set();
    Console.WriteLine("Unmounting (uploading pending files)...");
    var lockPath = Path.Combine(env.DataDir, "lock");
    for (int i = 0; i < 120; i++)
    {
        try
        {
            using var f = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            Console.WriteLine("Unmounted.");
            return 0;
        }
        catch (IOException) { await Task.Delay(500); }
    }
    Console.WriteLine("Still mounted after 60 s - files may still be uploading.");
    return 1;
}

static void TryDelete(string path)
{
    try { File.Delete(path); } catch (IOException) { }
}
