using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KategoriSecici.Services;

/// <summary>
/// Grup aramalari icin LiveKit SFU baglantisi.
///  - Kullaniciya sadece kendi aramasindaki odaya girebilen, kisa omurlu bir JWT verilir
///    (LiveKit bagliyken token'i kendisi yeniler).
///  - Kullanici aramadan cikinca / baglantisi kopunca sunucu onu LiveKit odasindan da atar,
///    boylece elinde kalan token ile dinlemeye devam edemez.
/// LIVEKIT_API_KEY / LIVEKIT_API_SECRET / LIVEKIT_URL yoksa kapali kalir ve tarayicilar
/// eski dogrudan (mesh) baglantiyla konusur.
/// </summary>
public class LiveKitService
{
    private static readonly TimeSpan TokenLifetime = TimeSpan.FromMinutes(2);

    private readonly string? _key;
    private readonly string? _secret;
    private readonly string? _publicUrl;
    private readonly string? _internalUrl;
    private readonly IHttpClientFactory _http;
    private readonly ILogger<LiveKitService> _log;

    public LiveKitService(IConfiguration configuration, IHttpClientFactory http, ILogger<LiveKitService> log)
    {
        _key = configuration["LIVEKIT_API_KEY"];
        _secret = configuration["LIVEKIT_API_SECRET"];
        _publicUrl = configuration["LIVEKIT_URL"];
        _internalUrl = configuration["LIVEKIT_INTERNAL_URL"];
        _http = http;
        _log = log;
    }

    public bool Enabled =>
        !string.IsNullOrWhiteSpace(_key) &&
        !string.IsNullOrWhiteSpace(_secret) && _secret!.Length >= 32 &&
        !string.IsNullOrWhiteSpace(_publicUrl);

    public static string RoomName(int conversationId) => $"conv-{conversationId}";

    /// <summary>Aramaya katilan kullanici icin baglanti bilgisi (kapaliysa null).</summary>
    public object? JoinInfo(int conversationId, int userId, string displayName)
    {
        if (!Enabled)
        {
            return null;
        }

        var token = CreateToken(userId.ToString(), displayName, new Dictionary<string, object>
        {
            ["room"] = RoomName(conversationId),
            ["roomJoin"] = true,
            ["canPublish"] = true,
            ["canSubscribe"] = true,
            ["canPublishData"] = false,
            ["canUpdateOwnMetadata"] = false,
            ["canPublishSources"] = new[] { "microphone", "camera", "screen_share", "screen_share_audio" }
        }, TokenLifetime);

        return new { url = _publicUrl, token };
    }

    /// <summary>Kullaniciyi LiveKit odasindan atar (aramadan ciktiginda). Hata olursa sadece loglar.</summary>
    public async Task RemoveAsync(int conversationId, int userId)
    {
        if (!Enabled || string.IsNullOrWhiteSpace(_internalUrl))
        {
            return;
        }

        try
        {
            var room = RoomName(conversationId);
            var admin = CreateToken("watchly-server", null, new Dictionary<string, object>
            {
                ["room"] = room,
                ["roomAdmin"] = true
            }, TimeSpan.FromMinutes(1));

            var client = _http.CreateClient("livekit");
            using var req = new HttpRequestMessage(HttpMethod.Post, _internalUrl!.TrimEnd('/') + "/twirp/livekit.RoomService/RemoveParticipant")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { room, identity = userId.ToString() }), Encoding.UTF8, "application/json")
            };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", admin);
            using var res = await client.SendAsync(req);
            // 404: kullanici zaten odada degil (normal)
            if (!res.IsSuccessStatusCode && (int)res.StatusCode != 404)
            {
                _log.LogWarning("LiveKit RemoveParticipant {Status}", (int)res.StatusCode);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "LiveKit RemoveParticipant basarisiz");
        }
    }

    private string CreateToken(string identity, string? name, Dictionary<string, object> videoGrant, TimeSpan lifetime)
    {
        var now = DateTimeOffset.UtcNow;
        var payload = new Dictionary<string, object>
        {
            ["iss"] = _key!,
            ["sub"] = identity,
            ["nbf"] = now.AddSeconds(-10).ToUnixTimeSeconds(),
            ["exp"] = now.Add(lifetime).ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N"),
            ["video"] = videoGrant
        };
        if (!string.IsNullOrEmpty(name))
        {
            payload["name"] = name;
        }

        var header = B64(JsonSerializer.SerializeToUtf8Bytes(new { alg = "HS256", typ = "JWT" }));
        var body = B64(JsonSerializer.SerializeToUtf8Bytes(payload));
        var unsigned = header + "." + body;
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(_secret!));
        return unsigned + "." + B64(hmac.ComputeHash(Encoding.UTF8.GetBytes(unsigned)));
    }

    private static string B64(byte[] data) =>
        Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
