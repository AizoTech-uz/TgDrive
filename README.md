# TgDrive

Two small self-hosted tools built on Telegram:

| Part | What it does | Runs on |
|---|---|---|
| **TgDrive** (`src/`) | Turns a private Telegram channel into a Windows drive letter (e.g. `T:`). Files are encrypted on your PC before upload; Telegram only stores ciphertext. | Windows 10/11 (WinFsp) |
| **tgvault** (`tgvault/`) | A password manager as a Telegram Mini App. Type `/password` in your channel or bot chat and the app opens right there; unlock with your master password. Zero-knowledge: the vault is encrypted in the browser and stored **in Telegram** — the server keeps no copy on disk. | Any Docker host (one container) |

They are independent — use either one alone.

---

## 1. TgDrive — Telegram channel as a Windows disk

### How it works
- Files you write to the drive are first saved to a local *staging* folder, then (after a short pause) split into
  1 MiB blocks, encrypted with **AES-256-GCM** and uploaded to your channel as documents by your bot(s).
- Small files (≤ 4 MiB) are packed together into 64 MiB packs; big files are split into 512 MiB objects.
- The file/folder tree lives in a local SQLite database (`meta.db`). An **encrypted backup** of it is uploaded to the
  channel and referenced by a **pinned** manifest message — so a new PC restores the full tree automatically.
- Reads are fetched on demand, decrypted, and cached (encrypted) on disk — up to 4 GB, LRU.
- The master key is random (256-bit). It is wrapped with your *recovery password* (PBKDF2-SHA256, 600 000 rounds)
  and stored in the channel; locally it is protected with Windows DPAPI.

### Requirements
- Windows 10/11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/download) (to build)
- [WinFsp 2.x](https://winfsp.dev/rel/) (file-system driver; official installer from winfsp.dev / GitHub `winfsp/winfsp`)
- A Telegram account, plus:
  - **api_id / api_hash** — from <https://my.telegram.org> → *API development tools* (any app name; platform "Desktop").
  - **1–2 bots** — create with [@BotFather](https://t.me/BotFather) (`/newbot`), copy the tokens.
  - **A private channel** (a *channel*, not a group). Add the bot(s) as **administrators** with
    *Post messages*, *Edit messages of others*, *Delete messages of others*.

### Build
```powershell
git clone https://github.com/<you>/<this-repo>.git
cd <this-repo>
dotnet test                       # optional: 27 tests
dotnet publish src/TgDrive.App -c Release -r win-x64 --self-contained false -o dist
```

### Set up (once per PC)
```powershell
dist\TgDrive.exe env-template           # writes %USERPROFILE%\TgDrive-setup.env
notepad %USERPROFILE%\TgDrive-setup.env
```
Fill in:
```
API_ID=1234567
API_HASH=0123456789abcdef0123456789abcdef
BOT_TOKEN_1=123456789:AA...
BOT_TOKEN_2=                 # optional
CHANNEL=https://t.me/c/1234567890/1    # any link to a message in the channel, or the numeric id
RECOVERY_PASSWORD=long-password-you-will-not-forget
```
Then:
```powershell
dist\TgDrive.exe import-env    # checks every bot, creates (or unlocks) the drive, then WIPES the env file
dist\TgDrive.exe selftest      # upload/download speed test
dist\TgDrive.exe mount T:      # drive appears in Explorer; Ctrl+C or "TgDrive unmount" to stop
```
On a **second PC** use the same channel, bots and `RECOVERY_PASSWORD` — the existing drive and its folder tree are restored.
If you lose the recovery password *and* every PC that has the DPAPI key, the files cannot be decrypted.

### Commands
| Command | |
|---|---|
| `setup` | interactive alternative to `import-env` |
| `mount [T:]` / `unmount` | attach / detach the drive |
| `status` | sizes, pending uploads, cache |
| `ls [\dir]`, `put <file> [\dir]`, `get <\file> <dest>`, `rm <\path>` | work without mounting |
| `sync` | upload everything pending now |
| `get-fresh` | `get`, but bypass the local cache |

Data folder: `%LOCALAPPDATA%\TgDrive` (override with `TGDRIVE_DATA`): `secrets.dpapi`, `key.dpapi`, `meta.db`,
`staging\` (until uploaded), `cache\` (≤ 4 GB, encrypted), `logs\`.

### Limits and notes
- Speed depends on Telegram (typically 4–7 MB/s per bot). Opening a big file the first time downloads it.
- Not for databases or VMs that rewrite huge files constantly — every change re-uploads the changed object.
- **Never pin another message in the channel** — the pinned message is the drive manifest.
- Do not delete the bot's messages in the channel by hand: they are your file contents.

---

## 2. tgvault — password Mini App (one Docker container)

### Security model
- Encryption happens **in the browser** (WebCrypto): PBKDF2-SHA256 (600 000 rounds) → AES-256-GCM.
  The master password and the plaintext never leave the device. Only `{salt, iv, ciphertext}` is sent to the server.
- **The vault lives in Telegram**: one `vault.json` document in your private chat with the bot, pinned there and
  edited in place on every save. The server keeps it only in memory; its disk holds nothing but the id of that
  message. Moving to another server needs no data copy — just run the container with the same bot token.
- Only Telegram users listed in `OWNER_ID` can load the vault: every API call carries Telegram's signed `initData`,
  verified with HMAC-SHA256 of your bot token.
- Nothing secret is baked into the image; the bot token comes from the environment at run time.
- The app locks itself after 5 minutes of inactivity. First start shows **"Welcome — create a password"**.
- Optional extra copy: Settings → *Send a backup copy to the bot chat*. Do not delete or unpin the pinned `vault.json` message.

### Requirements
- Docker (Linux containers)
- A bot token (a separate bot is recommended) and your numeric Telegram user id
  (e.g. from [@userinfobot](https://t.me/userinfobot))
- An **HTTPS** address that reaches the container — Telegram opens Mini Apps only over HTTPS.
  Easiest: [Cloudflare Tunnel](https://developers.cloudflare.com/cloudflare-one/connections/connect-networks/)
  (no open ports), or any reverse proxy with a TLS certificate.

### Run
```bash
cd tgvault
docker build -t tgvault .

cat > tgvault.env <<'EOF'
BOT_TOKEN=123456789:AA...
OWNER_ID=111111111
PUBLIC_URL=https://vault.example.com
CHANNEL_ID=1234567890          # optional: the channel where "/password" is accepted
EOF
chmod 600 tgvault.env

docker run -d --name tgvault --restart unless-stopped --env-file tgvault.env \
  -v tgvault-data:/data -p 127.0.0.1:8790:8080 \
  --read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges \
  tgvault
```
Point your HTTPS hostname to `http://127.0.0.1:8790`. Then:
1. Send `/start` to the bot once (it can only write to you after that).
2. In [@BotFather](https://t.me/BotFather): `/mybots` → your bot → *Bot Settings* → *Configure Mini App* →
   *Enable Mini App* → send your `PUBLIC_URL`. This makes `t.me/<bot>?startapp` open the app directly.
3. Use it:
   - **Bot chat:** `/start` or `/password` → **🔐 Open vault** (the bot also sets a menu button).
   - **Channel:** add the bot as admin (post + delete messages) and post `/password` — the bot deletes the command
     and posts an **🔐 Open vault** button that opens the Mini App right over the channel (step 2 is required for
     that; without it the button opens the bot chat). The post is never pinned.

| Variable | Required | |
|---|---|---|
| `BOT_TOKEN` or `BOT_TOKEN_FILE` | yes | bot token (or path to a file with it) |
| `OWNER_ID` | yes | allowed Telegram user ids, comma-separated |
| `PUBLIC_URL` | yes | the HTTPS address of the app |
| `CHANNEL_ID` | no | only accept `/password` from this channel |
| `DATA_DIR` | no | default `/data` (only message ids; the vault itself is in Telegram) |

To move to another server, run the same image there with the same `BOT_TOKEN`/`OWNER_ID` — the vault is loaded
from the pinned message in the bot chat.

**Forgot the master password?** Nobody can recover it — that is the point. Write it down somewhere safe.

### Local development
```powershell
$env:BOT_TOKEN="1:fake"; $env:OWNER_ID="1"; $env:PUBLIC_URL="http://localhost"; $env:DEV_NO_AUTH="1"; $env:VAULT_BACKEND="file"; $env:DATA_DIR="$PWD\.data"
dotnet run --project tgvault     # http://localhost:8080 — DEV_NO_AUTH skips the Telegram check and VAULT_BACKEND=file keeps the vault in a local file; never use them in production
```

---

## Telegram account risks — read before use

- **Terms of Service.** Telegram is not a backup service. Using it as storage is a grey area; abusive traffic can
  get bots, channels or the account **limited or banned**. If the channel or account disappears, so do the files.
  Keep another copy of anything important.
- **FLOOD_WAIT / rate limits.** Large uploads are throttled; TgDrive waits and retries, which can be slow.
- **Use a separate account if you can.** Your `api_id/api_hash` are tied to your phone number. Do not share them,
  and never paste them into chats or issues.
- **Bot tokens = full control of the bot.** Anyone with the token can read/delete what the bot can. If a token
  leaks, revoke it in @BotFather (`/revoke`) and update your settings.
- **Channel admins.** Every admin of the channel can delete messages (= your data). Keep the channel private
  and the admin list minimal.
- **Encryption protects content, not metadata.** Telegram can see that you upload N encrypted documents of some
  size and when; it cannot see file names or contents.
- **Lost account = lost access.** Enable Telegram two-step verification on the account that owns the channel.
- **Mini App data** goes through your HTTPS endpoint (e.g. Cloudflare). It is ciphertext, but the provider sees
  traffic metadata.

## Project layout
```
src/TgDrive.Core       crypto, metadata DB, drive engine, cache (no Windows/Telegram dependencies)
src/TgDrive.Telegram   MTProto object store (WTelegramClient)
src/TgDrive.App        CLI + WinFsp file system (TgDrive.exe)
tgvault/              password Mini App: ASP.NET Core minimal API + static UI + Bot API worker, Dockerfile
tests/                 MSTest (engine, crypto, file system, Mini App auth/storage)
```

Dependencies: WTelegramClient (MIT), winfsp.net (GPLv3 with FLOSS exception — see winfsp.dev),
Microsoft.Data.Sqlite. No other third-party code; the Mini App UI is plain JS.
