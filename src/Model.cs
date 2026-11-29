using System.Text.Json.Nodes;

namespace Signal;

public enum NotificationChannelType { Email, Sms, Push, InApp }

public enum NotificationStatus
{
    /// <summary>Accepted and queued in Relay (possibly retrying).</summary>
    Queued,
    /// <summary>The provider accepted it.</summary>
    Sent,
    /// <summary>The provider (or device) confirmed delivery — set from provider callbacks.</summary>
    Delivered,
    /// <summary>Permanently failed (rejected by the provider, or retries exhausted).</summary>
    Failed,
}

/// <summary>A tenant-owned template. Authoring is out of scope for Signal (Kiln/Canvas own that later); Signal resolves key + locale + data into a message.</summary>
public sealed record NotificationTemplate(string Key, NotificationChannelType Channel, string Locale, string? Subject, string Body, bool IsHtml = false);

/// <summary>A template the product ships (registered with <c>AddSignalTemplate</c>), used when the tenant has none of its own for that key.</summary>
public sealed record ProductTemplate(NotificationTemplate Template);

public sealed class NotificationRequest
{
    public required NotificationChannelType Channel { get; init; }
    public required string TemplateKey { get; init; }
    /// <summary>Email address, E.164 phone number, device token, or (in-app) the user id.</summary>
    public required string Recipient { get; init; }
    public JsonObject? Data { get; init; }
    /// <summary>BCP-47, e.g. "fr-CA". Falls back to language ("fr"), then the invariant "" template.</summary>
    public string? Locale { get; init; }
    /// <summary>Repeating a request with the same key returns the original notification instead of sending again.</summary>
    public string? IdempotencyKey { get; init; }
    /// <summary>E-mail: the sender's display name for this message (e.g. "Acme OÜ via Example"); the address stays the channel's.</summary>
    public string? SenderName { get; init; }
    /// <summary>E-mail: where replies go (e.g. a routing address for a ticket). Must be a valid address.</summary>
    public string? ReplyTo { get; init; }
    /// <summary>
    /// E-mail: files sent with the message (an invoice's PDF and e-invoice XML). They travel with the queued message, so keep them
    /// small: at most <see cref="NotificationAttachment.MaxCount"/> files and <see cref="NotificationAttachment.MaxTotalBytes"/> in all.
    /// </summary>
    public IReadOnlyList<NotificationAttachment> Attachments { get; init; } = [];
}

/// <summary>A file sent with an e-mail: its name as the recipient sees it, its media type and its bytes.</summary>
public sealed record NotificationAttachment(string FileName, string ContentType, byte[] Content)
{
    public const int MaxCount = 10;
    public const int MaxTotalBytes = 10 * 1024 * 1024;
    public const int MaxFileNameLength = 120;
}

/// <summary>Attachments on a channel other than e-mail, too many or too large, or with an unsafe name or media type.</summary>
public sealed class InvalidAttachmentException(string reason) : SignalException($"The attachments are refused: {reason}");

/// <summary>A fully rendered message as handed to a channel adapter.</summary>
public sealed record RenderedMessage(NotificationChannelType Channel, string Recipient, string? Subject, string Body, bool IsHtml, IReadOnlyDictionary<string, string> Data,
    string? SenderName = null, string? ReplyTo = null, IReadOnlyList<NotificationAttachment>? Attachments = null);

public sealed record NotificationRecord(
    Guid Id, string TenantId, NotificationChannelType Channel, string TemplateKey, string Recipient, NotificationStatus Status,
    string? ProviderMessageId, string? Error, int Attempts, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, string? IdempotencyKey = null);

public sealed class NotificationQuery
{
    public NotificationChannelType? Channel { get; init; }
    public NotificationStatus? Status { get; init; }
    public string? Recipient { get; init; }
    public string? TemplateKey { get; init; }
    public int Skip { get; init; }
    public int Take { get; init; } = 50;
}

public sealed record InboxItem(Guid Id, string UserId, string? Title, string Body, IReadOnlyDictionary<string, string> Data, DateTimeOffset CreatedAt, DateTimeOffset? ReadAt);

public class SignalException(string message) : Exception(message);
public sealed class TemplateNotFoundException(string key, NotificationChannelType channel, string? locale)
    : SignalException($"No {channel} template '{key}' (locale '{locale ?? "-"}') exists for this tenant.");
public sealed class MissingTemplateVariableException(string variable) : SignalException($"The template uses '{{{{{variable}}}}}' but no such value was provided.");
public sealed class InvalidRecipientException(NotificationChannelType channel, string recipient) : SignalException($"'{recipient}' is not a valid {channel} recipient.");
public sealed class InvalidReplyToException(string replyTo) : SignalException($"'{replyTo}' is not a valid reply-to address.");
public sealed class ChannelNotConfiguredException(NotificationChannelType channel) : SignalException($"No {channel} channel is configured.");

/// <summary>Throw from a channel when retrying can't help (bad address, unregistered device…). Anything else is treated as transient.</summary>
public sealed class ChannelPermanentException(string message, Exception? inner = null) : SignalException(message) { public Exception? Cause { get; } = inner; }
