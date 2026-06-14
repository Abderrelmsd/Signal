using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Bedrock;
using Relay;
using Signal.Data;

namespace Signal;

internal sealed record SignalJob(Guid NotificationId, string TenantId, RenderedMessage Message);

internal sealed class TemplateStore(ISignalDbFactory dbf, ITenantContext tenant) : ITemplateStore
{
    public async Task UpsertAsync(NotificationTemplate t, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        if (string.IsNullOrWhiteSpace(t.Key)) throw new ArgumentException("Template key is required.");
        await using var db = TenantDb();
        var locale = Normalize(t.Locale);
        var row = await db.Templates.SingleOrDefaultAsync(x => x.Key == t.Key && x.Channel == t.Channel && x.Locale == locale, ct);
        if (row is null) db.Templates.Add(row = new TemplateRow { TenantId = tenantId, Key = t.Key, Channel = t.Channel, Locale = locale });
        (row.Subject, row.Body, row.IsHtml) = (t.Subject, t.Body, t.IsHtml);
        await db.SaveChangesAsync(ct);
    }

    public async Task<NotificationTemplate?> ResolveAsync(string key, NotificationChannelType channel, string? locale, CancellationToken ct = default)
    {
        await using var db = TenantDb();
        var candidates = new List<string>();
        var l = Normalize(locale);
        if (l.Length > 0) { candidates.Add(l); if (l.Contains('-')) candidates.Add(l[..l.IndexOf('-')]); }
        candidates.Add("");
        var rows = await db.Templates.Where(x => x.Key == key && x.Channel == channel && candidates.Contains(x.Locale)).ToListAsync(ct);
        foreach (var c in candidates)
            if (rows.FirstOrDefault(r => r.Locale == c) is { } r) return new NotificationTemplate(r.Key, r.Channel, r.Locale, r.Subject, r.Body, r.IsHtml);
        return null;
    }

    public async Task<IReadOnlyList<NotificationTemplate>> ListAsync(CancellationToken ct = default)
    {
        await using var db = TenantDb();
        return [.. (await db.Templates.OrderBy(t => t.Key).ThenBy(t => t.Channel).ThenBy(t => t.Locale).ToListAsync(ct)).Select(r => new NotificationTemplate(r.Key, r.Channel, r.Locale, r.Subject, r.Body, r.IsHtml))];
    }

    public async Task<bool> DeleteAsync(string key, NotificationChannelType channel, string locale, CancellationToken ct = default)
    {
        await using var db = TenantDb();
        var l = Normalize(locale);
        var row = await db.Templates.SingleOrDefaultAsync(x => x.Key == key && x.Channel == channel && x.Locale == l, ct);
        if (row is null) return false;
        db.Templates.Remove(row);
        await db.SaveChangesAsync(ct);
        return true;
    }

    private SignalDb TenantDb() { tenant.RequireTenantId(); return dbf.CreateTenant(); }
    private static string Normalize(string? locale) => (locale ?? "").Trim().Replace('_', '-').ToLowerInvariant();
}

internal sealed class NotificationService(ISignalDbFactory dbf, ITemplateStore templates, ITemplateRenderer renderer, IRelayOutbox outbox,
    IEnumerable<INotificationChannel> channels, ITenantContext tenant, TimeProvider time) : INotificationService, INotificationStatus
{
    private readonly Dictionary<NotificationChannelType, INotificationChannel> _channels = channels.ToDictionary(c => c.Channel);

    public async Task<NotificationRecord> SendAsync(NotificationRequest r, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        var channel = _channels.GetValueOrDefault(r.Channel) ?? throw new ChannelNotConfiguredException(r.Channel);
        if (string.IsNullOrWhiteSpace(r.Recipient) || !channel.IsValidRecipient(r.Recipient)) throw new InvalidRecipientException(r.Channel, r.Recipient ?? "");

        await using var db = dbf.CreateTenant();
        if (r.IdempotencyKey is not null && await db.Notifications.SingleOrDefaultAsync(n => n.IdempotencyKey == r.IdempotencyKey, ct) is { } existing)
            return Map(existing);

        var template = await templates.ResolveAsync(r.TemplateKey, r.Channel, r.Locale, ct) ?? throw new TemplateNotFoundException(r.TemplateKey, r.Channel, r.Locale);
        var message = new RenderedMessage(r.Channel, r.Recipient,
            template.Subject is null ? null : renderer.Render(template.Subject, r.Data, html: false).ReplaceLineEndings(" "),
            renderer.Render(template.Body, r.Data, template.IsHtml), template.IsHtml,
            (r.Data ?? []).Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => kv.Value!.ToString()));

        var now = time.GetUtcNow();
        var row = new NotificationRow
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Channel = r.Channel, TemplateKey = r.TemplateKey, Recipient = r.Recipient,
            Status = NotificationStatus.Queued, CreatedAt = now, UpdatedAt = now, IdempotencyKey = r.IdempotencyKey,
        };
        db.Notifications.Add(row);
        await db.SaveChangesAsync(ct);

        await outbox.EnqueueAsync(new RelayEnvelope
        {
            Destination = SignalDestination.DestinationFor(r.Channel), TenantId = tenantId, MessageId = row.Id,
            Payload = JsonSerializer.SerializeToUtf8Bytes(new SignalJob(row.Id, tenantId, message)),
        }, ct);
        return Map(row);
    }

    public async Task<NotificationRecord?> GetAsync(Guid id, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var row = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<NotificationRecord>> ListAsync(NotificationQuery? q = null, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        q ??= new NotificationQuery();
        await using var db = dbf.CreateTenant();
        var query = db.Notifications.AsQueryable();
        if (q.Channel is { } c) query = query.Where(n => n.Channel == c);
        if (q.Status is { } s) query = query.Where(n => n.Status == s);
        if (q.Recipient is not null) query = query.Where(n => n.Recipient == q.Recipient);
        if (q.TemplateKey is not null) query = query.Where(n => n.TemplateKey == q.TemplateKey);
        var rows = await query.OrderByDescending(n => n.CreatedAt).ThenByDescending(n => n.Id).Skip(Math.Max(0, q.Skip)).Take(Math.Clamp(q.Take, 1, 500)).ToListAsync(ct);
        return [.. rows.Select(Map)];
    }

    public async Task<bool> RecordProviderStatusAsync(string providerMessageId, NotificationStatus status, string? error = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(providerMessageId)) return false;
        await using var db = dbf.CreateSystem();
        var row = await db.Notifications.SingleOrDefaultAsync(n => n.ProviderMessageId == providerMessageId, ct);
        if (row is null) return false;
        if (row.Status == NotificationStatus.Delivered && status != NotificationStatus.Failed) return true; // callbacks can arrive out of order/duplicated
        row.Status = status;
        row.Error = status == NotificationStatus.Failed ? error : null;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return true;
    }

    internal static NotificationRecord Map(NotificationRow r) => new(r.Id, r.TenantId, r.Channel, r.TemplateKey, r.Recipient, r.Status, r.ProviderMessageId, r.Error, r.Attempts, r.CreatedAt, r.UpdatedAt, r.IdempotencyKey);
}

/// <summary>Relay destination family <c>signal:{channel}</c>: one breaker and dead-letter queue per channel.</summary>
internal sealed class SignalDestination(ISignalDbFactory dbf, IEnumerable<INotificationChannel> channels, ITenantContextAccessor tenants, TimeProvider time,
    ILogger<SignalDestination> logger) : IRelayDestination
{
    public const string Prefix = "signal:";
    public string Name => "signal";
    public bool Handles(string destination) => destination.StartsWith(Prefix, StringComparison.Ordinal);
    public static string DestinationFor(NotificationChannelType c) => Prefix + c.ToString().ToLowerInvariant();

    private readonly Dictionary<NotificationChannelType, INotificationChannel> _channels = channels.ToDictionary(c => c.Channel);

    public async Task DeliverAsync(RelayMessage m, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<SignalJob>(m.Payload) ?? throw new RelayPermanentFailureException("Unreadable Signal job.");
        using var _ = tenants.Use(job.TenantId);
        if (!_channels.TryGetValue(job.Message.Channel, out var channel)) throw new InvalidOperationException($"No {job.Message.Channel} channel is configured on this instance.");

        try
        {
            var result = await channel.SendAsync(job.Message, ct);
            await Update(job.NotificationId, m.Attempts, r => { r.Status = NotificationStatus.Sent; r.ProviderMessageId = result.ProviderMessageId; r.Error = null; }, ct);
        }
        catch (ChannelPermanentException ex)
        {
            await Update(job.NotificationId, m.Attempts, r => { r.Status = NotificationStatus.Failed; r.Error = ex.Message; }, CancellationToken.None);
            throw new RelayPermanentFailureException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Update(job.NotificationId, m.Attempts, r => r.Error = $"{ex.GetType().Name}: {ex.Message}", CancellationToken.None); // still Queued; Relay retries
            throw;
        }
    }

    public async Task OnDeadLetteredAsync(RelayMessage m, string reason, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<SignalJob>(m.Payload);
        if (job is null) return;
        using var _ = tenants.Use(job.TenantId);
        await Update(job.NotificationId, m.Attempts, r => { r.Status = NotificationStatus.Failed; r.Error = reason; }, ct);
    }

    private async Task Update(Guid id, int attempts, Action<NotificationRow> change, CancellationToken ct)
    {
        await using var db = dbf.CreateTenant();
        var row = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id, ct);
        if (row is null) { logger.LogWarning("Notification {Id} vanished before its status could be updated", id); return; }
        if (row.Status == NotificationStatus.Delivered) return; // a provider callback already advanced it
        change(row);
        row.Attempts = Math.Max(row.Attempts, attempts);
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }
}

internal sealed class InAppChannel(ISignalDbFactory dbf, ITenantContext tenant, TimeProvider time, IInboxNotifier? notifier = null) : INotificationChannel, IInbox
{
    public NotificationChannelType Channel => NotificationChannelType.InApp;
    public bool IsValidRecipient(string recipient) => !string.IsNullOrWhiteSpace(recipient) && recipient.Length <= 200;

    public async Task<ChannelSendResult> SendAsync(RenderedMessage m, CancellationToken ct)
    {
        var tenantId = tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var row = new InboxRow
        {
            Id = Guid.NewGuid(), TenantId = tenantId, UserId = m.Recipient, Title = m.Subject, Body = m.Body, CreatedAt = time.GetUtcNow(),
            DataJson = JsonSerializer.Serialize(m.Data),
        };
        db.Inbox.Add(row);
        await db.SaveChangesAsync(ct);
        if (notifier is not null)
            try { await notifier.NotifyAsync(tenantId, m.Recipient, Map(row), ct); } catch { /* realtime is best effort; the item is stored */ }
        return new ChannelSendResult(row.Id.ToString()); // in-app is "delivered" the moment it's stored
    }

    public async Task<IReadOnlyList<InboxItem>> ListAsync(string userId, bool unreadOnly = false, int skip = 0, int take = 50, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var q = db.Inbox.Where(i => i.UserId == userId);
        if (unreadOnly) q = q.Where(i => i.ReadAt == null);
        return [.. (await q.OrderByDescending(i => i.CreatedAt).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct)).Select(Map)];
    }

    public async Task<int> CountUnreadAsync(string userId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        return await db.Inbox.CountAsync(i => i.UserId == userId && i.ReadAt == null, ct);
    }

    public async Task<bool> MarkReadAsync(string userId, Guid itemId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var row = await db.Inbox.SingleOrDefaultAsync(i => i.Id == itemId && i.UserId == userId, ct); // users can only touch their own items
        if (row is null) return false;
        row.ReadAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<int> MarkAllReadAsync(string userId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var db = dbf.CreateTenant();
        var rows = await db.Inbox.Where(i => i.UserId == userId && i.ReadAt == null).ToListAsync(ct);
        foreach (var r in rows) r.ReadAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        return rows.Count;
    }

    private static InboxItem Map(InboxRow r) => new(r.Id, r.UserId, r.Title, r.Body, JsonSerializer.Deserialize<Dictionary<string, string>>(r.DataJson) ?? [], r.CreatedAt, r.ReadAt);
}
