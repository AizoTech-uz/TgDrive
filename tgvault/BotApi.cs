using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TgVault;

public sealed class BotApi(AppConfig cfg) : IDisposable
{
    private readonly HttpClient _http = new()
    {
        BaseAddress = new Uri($"https://api.telegram.org/bot{cfg.BotToken}/"),
        Timeout = TimeSpan.FromSeconds(75),
    };

    public async Task<JsonNode?> CallAsync(string method, object payload, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
        using var res = await _http.PostAsync(method, content, ct);
        return await ReadResultAsync(res, method, ct);
    }

    public async Task<JsonNode?> CallWithFileAsync(string method, Dictionary<string, string> fields,
        string fileField, string fileName, byte[] bytes, CancellationToken ct)
    {
        using var form = new MultipartFormDataContent();
        foreach (var (k, v) in fields) form.Add(new StringContent(v), k);
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        form.Add(file, fileField, fileName);
        using var res = await _http.PostAsync(method, form, ct);
        return await ReadResultAsync(res, method, ct);
    }

    public async Task<byte[]> DownloadAsync(string fileId, CancellationToken ct)
    {
        var info = await CallAsync("getFile", new { file_id = fileId }, ct);
        var path = info!["file_path"]!.GetValue<string>();
        return await _http.GetByteArrayAsync(new Uri($"https://api.telegram.org/file/bot{cfg.BotToken}/{path}"), ct);
    }

    private static async Task<JsonNode?> ReadResultAsync(HttpResponseMessage res, string method, CancellationToken ct)
    {
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
        if (body?["ok"]?.GetValue<bool>() != true)
            throw new BotApiException(method, body?["description"]?.GetValue<string>() ?? res.StatusCode.ToString());
        return body["result"];
    }

    public string Safe(Exception e) => e.Message.Replace(cfg.BotToken, "***");

    public void Dispose() => _http.Dispose();
}

public sealed class BotApiException(string method, string description) : Exception($"{method}: {description}")
{
    public string Description { get; } = description;
}
