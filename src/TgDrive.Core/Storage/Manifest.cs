using System.Text.Json;
using System.Text.Json.Serialization;
using TgDrive.Core.Crypto;

namespace TgDrive.Core.Storage;

public sealed class Manifest
{
    [JsonPropertyName("app")] public string App { get; set; } = "tgdrive";
    [JsonPropertyName("v")] public int Version { get; set; } = 1;
    [JsonPropertyName("drive")] public string DriveId { get; set; } = Guid.NewGuid().ToString("N");
    [JsonPropertyName("key")] public KeyWrap? Key { get; set; }
    [JsonPropertyName("check")] public string KeyCheck { get; set; } = "";
    [JsonPropertyName("meta")] public List<MetaBackup> Backups { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = false };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public Manifest Clone() => Parse(ToJson())!;

    public static string ComputeKeyCheck(byte[] masterKey) =>
        Convert.ToBase64String(System.Security.Cryptography.HMACSHA256.HashData(masterKey, "tgdrive/keycheck/v1"u8)[..16]);

    public static Manifest? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var m = JsonSerializer.Deserialize<Manifest>(json, Json);
            return m?.App == "tgdrive" ? m : null;
        }
        catch (JsonException) { return null; }
    }
}

public sealed class MetaBackup
{
    [JsonPropertyName("loc")] public string Location { get; set; } = "";
    [JsonPropertyName("salt")] public string Salt { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
    [JsonPropertyName("time")] public long TimeUtc { get; set; }
}
