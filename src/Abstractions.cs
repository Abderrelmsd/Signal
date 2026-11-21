namespace Signal;

public sealed record ChannelSendResult(string? ProviderMessageId);

/// <summary>One delivery channel. Provider adapters (SMTP, Twilio, FCM…) and the in-app inbox implement this.</summary>
public interface INotificationChannel
{
    NotificationChannelType Channel { get; }

    /// <summary>Format check performed before anything is queued.</summary>
    bool IsValidRecipient(string recipient);

    /// <summary>Delivers the message. Throw <see cref="ChannelPermanentException"/> when retrying can't help; any other exception is retried by Relay.</summary>
    Task<ChannelSendResult> SendAsync(RenderedMessage message, CancellationToken cancellationToken);
}

public interface INotificationService
{
    /// <summary>The channels this instance can send on (a request for another is refused).</summary>
    IReadOnlyCollection<NotificationChannelType> Channels { get; }

    /// <summary>Renders the tenant's template and queues the notification durably in Relay. Acts on the ambient Bedrock tenant.</summary>
    Task<NotificationRecord> SendAsync(NotificationRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// As <see cref="SendAsync"/>, inside the caller's transaction: the notification and its Relay message are written on
    /// <paramref name="connection"/> (the tenant's cluster) and commit or roll back with the caller's change. Needs
    /// <see cref="SignalOptions.RelayTable"/> (the cluster's Relay table).
    /// </summary>
    Task<NotificationRecord> SendInTransactionAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? transaction, NotificationRequest request,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Messages that belong to no tenant: account e-mails such as a password reset or an address confirmation, sent before the
/// person has (or is signed in to) any tenant. Only the product's templates (<c>AddSignalTemplate</c>) are used, never a
/// tenant's; in-app is refused (an inbox belongs to a tenant). The notification is recorded in the system context under
/// <see cref="SystemTenantId"/> and delivered through Relay like any other.
/// </summary>
public interface ISystemNotificationService
{
    /// <summary>The tenant id system messages are recorded under: no real tenant (tenant ids are never this value).</summary>
    const string SystemTenantId = "_system";

    /// <summary>Renders the product template and queues the message durably. Idempotency keys are scoped to system messages.</summary>
    Task<NotificationRecord> SendAsync(NotificationRequest request, CancellationToken cancellationToken = default);

    /// <summary>A system message's status (system messages are not visible through a tenant's <see cref="INotificationStatus"/>).</summary>
    Task<NotificationRecord?> GetAsync(Guid notificationId, CancellationToken cancellationToken = default);
}

/// <summary>Queryable delivery status per notification (Atrium surfaces this).</summary>
public interface INotificationStatus
{
    Task<NotificationRecord?> GetAsync(Guid notificationId, CancellationToken cancellationToken = default);
    Task<IReadOnlyList<NotificationRecord>> ListAsync(NotificationQuery? query = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// For provider callbacks (Twilio status webhooks, SES/SNS events, FCM receipts): updates a notification by the provider's message id.
    /// Works across tenants (system context), so it can be called from an unauthenticated webhook endpoint you have already verified.
    /// </summary>
    Task<bool> RecordProviderStatusAsync(string providerMessageId, NotificationStatus status, string? error = null, CancellationToken cancellationToken = default);
}

public interface ITemplateStore
{
    Task UpsertAsync(NotificationTemplate template, CancellationToken ct = default);
    /// <summary>Exact locale, then the language part, then the invariant (empty) locale.</summary>
    Task<NotificationTemplate?> ResolveAsync(string key, NotificationChannelType channel, string? locale, CancellationToken ct = default);
    Task<IReadOnlyList<NotificationTemplate>> ListAsync(CancellationToken ct = default);
    Task<bool> DeleteAsync(string key, NotificationChannelType channel, string locale, CancellationToken ct = default);
}

public interface ITemplateRenderer
{
    /// <summary>Substitutes <c>{{path.to.value}}</c>; values are HTML-encoded when <paramref name="html"/> (use <c>{{{raw}}}</c> to opt out).</summary>
    string Render(string template, System.Text.Json.Nodes.JsonObject? data, bool html);
}

/// <summary>The in-app inbox (a user's notification feed).</summary>
public interface IInbox
{
    Task<IReadOnlyList<InboxItem>> ListAsync(string userId, bool unreadOnly = false, int skip = 0, int take = 50, CancellationToken ct = default);
    Task<int> CountUnreadAsync(string userId, CancellationToken ct = default);
    Task<bool> MarkReadAsync(string userId, Guid itemId, CancellationToken ct = default);
    Task<int> MarkAllReadAsync(string userId, CancellationToken ct = default);
}

/// <summary>Optional realtime hook fired after an in-app item is stored (wire to Pulse in the host).</summary>
public interface IInboxNotifier
{
    Task NotifyAsync(string tenantId, string userId, InboxItem item, CancellationToken ct = default);
}
