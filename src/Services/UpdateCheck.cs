using System.Net.Http;
using System.Text.Json;

namespace ForkCode.Services;

/// <summary>
/// GitHub'daki son sürüm bu programdan yeni mi. Yalnız herkese açık sürüm listesi okunur; kullanıcıyla ilgili
/// bir şey gönderilmez. Ağ yoksa ya da cevap beklenmedikse sessizce "yeni sürüm yok" denir.
/// </summary>
public static class UpdateCheck
{
    public const string Latest = "https://api.github.com/repos/z00mggwp/forkcode/releases/latest";

    public static string PageOf(Version version) => $"https://github.com/z00mggwp/forkcode/releases/tag/v{version.ToString(3)}";

    public static async Task<Version?> NewerAsync(Version current, HttpMessageHandler? handler = null)
    {
        try
        {
            using var http = handler is null ? new HttpClient() : new HttpClient(handler, false);
            http.Timeout = TimeSpan.FromSeconds(10);
            using var request = new HttpRequestMessage(HttpMethod.Get, Latest);
            // GitHub, User-Agent olmayan isteği reddeder; sürüm numarası bile eklenmez.
            request.Headers.UserAgent.ParseAdd("ForkCode");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var response = await http.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            return Newer(await response.Content.ReadAsStringAsync(), current);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    /// <summary>Cevaptaki etiket (v1.2.0) daha yeniyse o sürüm. Cevaptan yalnız sayılar alınır, bağlantı alınmaz.</summary>
    public static Version? Newer(string json, Version current)
    {
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("tag_name", out var tag)
            || tag.ValueKind != JsonValueKind.String || !Version.TryParse(tag.GetString()!.TrimStart('v'), out var found))
            return null;
        static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));
        return Three(found) > Three(current) ? Three(found) : null;
    }
}
