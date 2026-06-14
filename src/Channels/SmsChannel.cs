using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Signal.Channels;

public sealed class TwilioOptions
{
    public string AccountSid { get; set; } = "";
    public string AuthToken { get; set; } = "";
    /// <summary>Sender number (E.164) — or use <see cref="MessagingServiceSid"/>.</summary>
    public string? From { get; set; }
    public string? MessagingServiceSid { get; set; }
    public Uri BaseAddress { get; set; } = new("https://api.twilio.com");
    /// <summary>Twilio calls this URL with delivery updates; forward them to <c>INotificationStatus.RecordProviderStatusAsync(MessageSid, …)</c>.</summary>
    public Uri? StatusCallback { get; set; }
}

/// <summary>SMS via Twilio's REST API. The provider message id is the Twilio <c>MessageSid</c>.</summary>
public sealed partial class TwilioSmsChannel(HttpClient http, TwilioOptions options) : INotificationChannel
{
    public NotificationChannelType Channel => NotificationChannelType.Sms;
    public bool IsValidRecipient(string recipient) => E164().IsMatch(recipient);

    public async Task<ChannelSendResult> SendAsync(RenderedMessage message, CancellationToken ct)
    {
        var form = new List<KeyValuePair<string, string>> { new("To", message.Recipient), new("Body", message.Body) };
        if (options.MessagingServiceSid is not null) form.Add(new("MessagingServiceSid", options.MessagingServiceSid));
        else form.Add(new("From", options.From ?? throw new SignalException("Twilio needs From or MessagingServiceSid.")));
        if (options.StatusCallback is not null) form.Add(new("StatusCallback", options.StatusCallback.ToString()));

        using var req = new HttpRequestMessage(HttpMethod.Post, new Uri(options.BaseAddress, $"/2010-04-01/Accounts/{Uri.EscapeDataString(options.AccountSid)}/Messages.json")) { Content = new FormUrlEncodedContent(form) };
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.AccountSid}:{options.AuthToken}")));

        using var res = await http.SendAsync(req, ct);
        var body = await res.Content.ReadAsStringAsync(ct);
        if (res.IsSuccessStatusCode)
        {
            using var doc = JsonDocument.Parse(body);
            return new ChannelSendResult(doc.RootElement.TryGetProperty("sid", out var sid) ? sid.GetString() : null);
        }

        var (code, msg) = ParseError(body);
        var text = $"Twilio {(int)res.StatusCode}{(code is null ? "" : $" ({code})")}: {msg ?? res.ReasonPhrase}";
        // 4xx (except auth/rate limits) means this message can never succeed: bad number, unreachable destination, blocked…
        if (res.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.UnprocessableEntity) throw new ChannelPermanentException(text);
        throw new HttpRequestException(text, null, res.StatusCode); // 401/403 (fix credentials), 429, 5xx: retry
    }

    private static (int? Code, string? Message) ParseError(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return (doc.RootElement.TryGetProperty("code", out var c) && c.TryGetInt32(out var ci) ? ci : null,
                doc.RootElement.TryGetProperty("message", out var m) ? m.GetString() : null);
        }
        catch (JsonException) { return (null, null); }
    }

    [GeneratedRegex(@"^\+[1-9]\d{6,14}$")]
    private static partial Regex E164();
}
