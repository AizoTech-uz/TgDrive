using System.Text.Json.Serialization;
using TgVault;

if (args.Contains("--healthcheck"))
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
    try
    {
        var port = Environment.GetEnvironmentVariable("PORT") ?? "8080";
        var ok = (await probe.GetAsync($"http://127.0.0.1:{port}/healthz")).IsSuccessStatusCode;
        return ok ? 0 : 1;
    }
    catch (Exception) { return 1; }
}

var cfg = AppConfig.FromEnvironment();
var builder = WebApplication.CreateBuilder(args);
builder.Services.AddSingleton(cfg);
builder.Services.AddSingleton<BotApi>();
if (cfg.VaultBackend == "file")
    builder.Services.AddSingleton<IVaultBackend>(new FileVaultBackend(Path.Combine(cfg.DataDir, "vault-dev.json")));
else
    builder.Services.AddSingleton<IVaultBackend, TelegramVaultBackend>();
builder.Services.AddSingleton<VaultStore>();
builder.Services.AddSingleton<TelegramBot>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TelegramBot>());
builder.WebHost.ConfigureKestrel(k =>
{
    k.Limits.MaxRequestBodySize = 2 * 1024 * 1024;
    k.AddServerHeader = false;
});
if (Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
    builder.WebHost.UseUrls("http://0.0.0.0:" + (Environment.GetEnvironmentVariable("PORT") ?? "8080"));

var app = builder.Build();

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self' https://telegram.org; style-src 'self'; img-src 'self' data:; " +
        "connect-src 'self'; frame-ancestors https://web.telegram.org https://webk.telegram.org https://webz.telegram.org; " +
        "base-uri 'none'; form-action 'none'";
    h["X-Content-Type-Options"] = "nosniff";
    h["Referrer-Policy"] = "no-referrer";
    h["X-Robots-Tag"] = "noindex, nofollow";
    h["Cache-Control"] = "no-store";
    await next();
});
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/healthz", () => Results.Text("ok"));

var api = app.MapGroup("/api");
api.AddEndpointFilter(async (ctx, next) =>
{
    var http = ctx.HttpContext;
    var initData = http.Request.Headers["X-Telegram-Init-Data"].ToString();
    long? user = TelegramAuth.ValidateAndGetUserId(initData, cfg.BotToken, TimeSpan.FromHours(24), DateTimeOffset.UtcNow);
    if (user is null && cfg.DevNoAuth && initData.Length == 0) user = cfg.OwnerIds.First();
    if (user is null)
        return Results.Json(new { error = "Open this app from Telegram" }, statusCode: 401);
    if (!cfg.OwnerIds.Contains(user.Value))
    {
        app.Logger.LogWarning("vault access refused for user {Id}", user);
        return Results.Json(new { error = "Access denied" }, statusCode: 403);
    }
    return await next(ctx);
});

api.AddEndpointFilter(async (ctx, next) =>
{
    try { return await next(ctx); }
    catch (VaultUnavailableException e) { return Results.Json(new { error = e.Message }, statusCode: 503); }
    catch (Exception e) when (e is BotApiException or HttpRequestException or TaskCanceledException)
    {
        app.Logger.LogWarning("telegram error: {Msg}", ctx.HttpContext.RequestServices.GetRequiredService<BotApi>().Safe(e));
        return Results.Json(new { error = "Telegram is not reachable, try again" }, statusCode: 503);
    }
});

api.MapGet("/vault", async (VaultStore store, CancellationToken ct) =>
    await store.GetAsync(ct) is { } d ? Results.Json(d) : Results.NotFound());

api.MapPut("/vault", async (SaveRequest req, VaultStore store, CancellationToken ct) =>
{
    if (string.IsNullOrWhiteSpace(req.Blob) || req.Blob.Length > VaultStore.MaxBlobChars)
        return Results.BadRequest(new { error = "bad size" });
    var (ok, version) = await store.TrySaveAsync(req.ExpectedVersion, req.Blob, ct);
    return ok ? Results.Json(new { version }) : Results.Json(new { error = "conflict", version }, statusCode: 409);
});

api.MapPost("/backup", async (TelegramBot bot, CancellationToken ct) =>
{
    await bot.SendBackupAsync(ct);
    return Results.Json(new { sent = true });
});

await app.RunAsync();
return 0;

internal sealed record SaveRequest(
    [property: JsonPropertyName("expectedVersion")] long ExpectedVersion,
    [property: JsonPropertyName("blob")] string Blob);

public partial class Program;
