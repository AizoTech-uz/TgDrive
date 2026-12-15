using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;

namespace TgVault;

public static class TelegramAuth
{
    public static long? ValidateAndGetUserId(string? initData, string botToken, TimeSpan maxAge, DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(initData) || initData.Length > 8192) return null;
        var fields = QueryHelpers.ParseQuery(initData);
        if (!fields.TryGetValue("hash", out var hashValues)) return null;
        var hash = hashValues.ToString();

        var dataCheck = string.Join('\n', fields
            .Where(f => f.Key != "hash")
            .OrderBy(f => f.Key, StringComparer.Ordinal)
            .Select(f => $"{f.Key}={f.Value}"));

        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
        var expected = HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(dataCheck));
        byte[] given;
        try { given = Convert.FromHexString(hash); }
        catch (FormatException) { return null; }
        if (!CryptographicOperations.FixedTimeEquals(expected, given)) return null;

        if (!fields.TryGetValue("auth_date", out var ad) || !long.TryParse(ad, out var authDate)) return null;
        var age = now - DateTimeOffset.FromUnixTimeSeconds(authDate);
        if (age > maxAge || age < TimeSpan.FromMinutes(-5)) return null;

        if (!fields.TryGetValue("user", out var userJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(userJson.ToString());
            return doc.RootElement.GetProperty("id").GetInt64();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException) { return null; }
    }

    public static string Sign(string botToken, long userId, DateTimeOffset authDate)
    {
        var fields = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["auth_date"] = authDate.ToUnixTimeSeconds().ToString(),
            ["query_id"] = "AAtest",
            ["user"] = $"{{\"id\":{userId},\"first_name\":\"Test\"}}",
        };
        var dataCheck = string.Join('\n', fields.Select(f => $"{f.Key}={f.Value}"));
        var secret = HMACSHA256.HashData(Encoding.UTF8.GetBytes("WebAppData"), Encoding.UTF8.GetBytes(botToken));
        var hash = Convert.ToHexStringLower(HMACSHA256.HashData(secret, Encoding.UTF8.GetBytes(dataCheck)));
        return string.Join('&', fields.Select(f => $"{f.Key}={Uri.EscapeDataString(f.Value)}")) + "&hash=" + hash;
    }
}
