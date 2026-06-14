using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Signal.Channels;

public sealed class FcmOptions
{
    public string ProjectId { get; set; } = "";
    /// <summary>The Google service-account key JSON (client_email, private_key, token_uri).</summary>
    public string ServiceAccountJson { get; set; } = "";
    public Uri BaseAddress { get; set; } = new("https://fcm.googleapis.com");
}

/// <summary>Push via Firebase Cloud Messaging HTTP v1, authenticating with a service-account JWT → OAuth2 access token (cached until shortly before expiry).</summary>
public sealed class FcmPushChannel(HttpClient http, FcmOptions options, TimeProvider? time = null) : INotificationChannel
{
    private const string Scope = "https://www.googleapis.com/auth/firebase.messaging";
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _tokenGate = new(1, 1);
    private (string Token, DateTimeOffset Expires)? _token;

    public NotificationChannelType Channel => NotificationChannelType.Push;
    public bool IsValidRecipient(string recipient) => recipient.Length is >= 20 and <= 4096 && !recipient.Any(char.IsWhiteSpace);

    public async Task<ChannelSendResult> SendAsync(RenderedMessage m, CancellationToken ct)
    {
        var message = new JsonObject
        {
            ["token"] = m.Recipient,
            ["notification"] = new JsonObject { ["title"] = m.Subject, ["body"] = m.Body },
            ["data"] = new JsonObject(m.Data.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)JsonValue.Create(kv.Value)))),
        };
        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseAddress, $"/v1/projects/{Uri.EscapeDataString(options.ProjectId)}/messages:send"))
        { Content = new StringContent(new JsonObject { ["message"] = message }.ToJsonString(), Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", await GetTokenAsync(ct));

        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (res.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(body);
            return new ChannelSendResult(doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null);
        }

        var status = ErrorStatus(body);
        var text = $"FCM {(int)res.StatusCode} {status}: {ErrorMessage(body)}";
        if (status is "UNREGISTERED" or "INVALID_ARGUMENT" or "NOT_FOUND" or "SENDER_ID_MISMATCH") throw new ChannelPermanentException(text); // dead/invalid device token
        if (res.StatusCode == HttpStatusCode.Unauthorized) _token = null;                                                                      // refresh next time
        throw new HttpRequestException(text, null, res.StatusCode);                                                                            // UNAVAILABLE, QUOTA_EXCEEDED, 5xx…
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        if (_token is { } t && t.Expires > _time.GetUtcNow().AddMinutes(1)) return t.Token;
        await _tokenGate.WaitAsync(ct);
        try
        {
            if (_token is { } t2 && t2.Expires > _time.GetUtcNow().AddMinutes(1)) return t2.Token;
            using var sa = JsonDocument.Parse(options.ServiceAccountJson);
            var email = sa.RootElement.GetProperty("client_email").GetString()!;
            var tokenUri = sa.RootElement.TryGetProperty("token_uri", out var tu) ? tu.GetString()! : "https://oauth2.googleapis.com/token";
            var assertion = SignJwt(email, sa.RootElement.GetProperty("private_key").GetString()!, tokenUri, _time.GetUtcNow());

            using var res = await http.PostAsync(tokenUri, new FormUrlEncodedContent([new("grant_type", "urn:ietf:params:oauth:grant-type:jwt-bearer"), new("assertion", assertion)]), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new HttpRequestException($"Could not obtain an FCM access token ({(int)res.StatusCode}).", null, res.StatusCode);
            using var doc = JsonDocument.Parse(body);
            var token = doc.RootElement.GetProperty("access_token").GetString()!;
            var expiresIn = doc.RootElement.TryGetProperty("expires_in", out var e) ? e.GetInt32() : 3600;
            _token = (token, _time.GetUtcNow().AddSeconds(expiresIn));
            return token;
        }
        finally { _tokenGate.Release(); }
    }

    internal static string SignJwt(string issuer, string privateKeyPem, string audience, DateTimeOffset now)
    {
        static string B64(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var header = B64(Encoding.UTF8.GetBytes("""{"alg":"RS256","typ":"JWT"}"""));
        var claims = B64(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["iss"] = issuer, ["scope"] = Scope, ["aud"] = audience, ["iat"] = now.ToUnixTimeSeconds(), ["exp"] = now.AddHours(1).ToUnixTimeSeconds(),
        }.ToJsonString()));
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privateKeyPem);
        return $"{header}.{claims}.{B64(rsa.SignData(Encoding.ASCII.GetBytes($"{header}.{claims}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1))}";
    }

    private static string ErrorStatus(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            var err = doc.RootElement.GetProperty("error");
            // FCM puts the specific reason (e.g. UNREGISTERED) in details[].errorCode; the top-level "status" is coarser.
            if (err.TryGetProperty("details", out var d) && d.ValueKind == JsonValueKind.Array)
                foreach (var item in d.EnumerateArray())
                    if (item.TryGetProperty("errorCode", out var c)) return c.GetString() ?? "";
            return err.TryGetProperty("status", out var s) ? s.GetString() ?? "" : "";
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException) { return ""; }
    }

    private static string ErrorMessage(string body)
    {
        try { using var doc = JsonDocument.Parse(body); return doc.RootElement.GetProperty("error").GetProperty("message").GetString() ?? ""; }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException) { return ""; }
    }
}
