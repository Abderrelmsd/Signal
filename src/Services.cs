using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Bedrock;
using Relay;
using Signal.Data;

namespace Signal;

internal sealed record SignalJob(Guid NotificationId, string TenantId, RenderedMessage Message);

internal sealed class TemplateStore(ISignalUnits units, ITenantContext tenant, IEnumerable<ProductTemplate> defaults) : ITemplateStore
{
    public async Task UpsertAsync(NotificationTemplate t, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        if (string.IsNullOrWhiteSpace(t.Key)) throw new ArgumentException("Template key is required.");
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var locale = Normalize(t.Locale);
        var row = await db.Templates.SingleOrDefaultAsync(x => x.Key == t.Key && x.Channel == t.Channel && x.Locale == locale, ct);
        if (row is null) db.Templates.Add(row = new TemplateRow { TenantId = tenantId, Key = t.Key, Channel = t.Channel, Locale = locale });
        (row.Subject, row.Body, row.IsHtml) = (t.Subject, t.Body, t.IsHtml);
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
    }

    public async Task<NotificationTemplate?> ResolveAsync(string key, NotificationChannelType channel, string? locale, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var candidates = Candidates(locale);
        var rows = await db.Templates.Where(x => x.Key == key && x.Channel == channel && candidates.Contains(x.Locale)).ToListAsync(ct);
        foreach (var c in candidates)
            if (rows.FirstOrDefault(r => r.Locale == c) is { } r) return new NotificationTemplate(r.Key, r.Channel, r.Locale, r.Subject, r.Body, r.IsHtml);
        // The tenant has none of its own: the product's template.
        return ResolveProduct(key, channel, locale);
    }

    /// <summary>The product's template only (no tenant involved): exact locale, then the language part, then the invariant locale.</summary>
    internal NotificationTemplate? ResolveProduct(string key, NotificationChannelType channel, string? locale)
    {
        var product = defaults.Select(d => d.Template).Where(t => t.Key == key && t.Channel == channel).ToList();
        foreach (var c in Candidates(locale))
            if (product.FirstOrDefault(t => Normalize(t.Locale) == c) is { } t) return t;
        return null;
    }

    private static List<string> Candidates(string? locale)
    {
        var candidates = new List<string>();
        var l = Normalize(locale);
        if (l.Length > 0) { candidates.Add(l); if (l.Contains('-')) candidates.Add(l[..l.IndexOf('-')]); }
        candidates.Add("");
        return candidates;
    }

    public async Task<IReadOnlyList<NotificationTemplate>> ListAsync(CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        return [.. (await db.Templates.OrderBy(t => t.Key).ThenBy(t => t.Channel).ThenBy(t => t.Locale).ToListAsync(ct)).Select(r => new NotificationTemplate(r.Key, r.Channel, r.Locale, r.Subject, r.Body, r.IsHtml))];
    }

    public async Task<bool> DeleteAsync(string key, NotificationChannelType channel, string locale, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var l = Normalize(locale);
        var row = await db.Templates.SingleOrDefaultAsync(x => x.Key == key && x.Channel == channel && x.Locale == l, ct);
        if (row is null) return false;
        db.Templates.Remove(row);
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
        return true;
    }

    private static string Normalize(string? locale) => (locale ?? "").Trim().Replace('_', '-').ToLowerInvariant();
}

internal sealed class NotificationService(ISignalUnits units, ITemplateStore templates, ITemplateRenderer renderer, IRelayOutbox outbox,
    IEnumerable<INotificationChannel> channels, ITenantContext tenant, ITenantContextAccessor tenants, TimeProvider time,
    Microsoft.Extensions.Options.IOptions<SignalOptions> options) : INotificationService, INotificationStatus
{
    private readonly Dictionary<NotificationChannelType, INotificationChannel> _channels = channels.ToDictionary(c => c.Channel);

    public IReadOnlyCollection<NotificationChannelType> Channels => _channels.Keys;

    public async Task<NotificationRecord> SendInTransactionAsync(Npgsql.NpgsqlConnection connection, Npgsql.NpgsqlTransaction? transaction, NotificationRequest r,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(connection);
        var o = options.Value;
        if (o.RelayTable is null) throw new InvalidOperationException("Sending inside a transaction needs SignalOptions.RelayTable.");
        var (tenantId, message) = await PrepareAsync(r, ct);
        var now = time.GetUtcNow();
        var row = new NotificationRow
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Channel = r.Channel, TemplateKey = r.TemplateKey, Recipient = r.Recipient,
            Status = NotificationStatus.Queued, CreatedAt = now, UpdatedAt = now, IdempotencyKey = r.IdempotencyKey,
        };

        // Idempotent: a repeated key inserts nothing and sends nothing (the original stands).
        await using (var insert = new Npgsql.NpgsqlCommand(
            $"""INSERT INTO {o.NotificationsTable} ("Id", tenant_id, "Channel", "TemplateKey", "Recipient", "Status", "Attempts", "CreatedAt", "UpdatedAt", "IdempotencyKey") """ +
            "VALUES (@id, @tenant, @channel, @template, @recipient, @status, 0, @at, @at, @key) ON CONFLICT DO NOTHING", connection, transaction))
        {
            insert.Parameters.AddWithValue("id", row.Id);
            insert.Parameters.AddWithValue("tenant", tenantId);
            insert.Parameters.AddWithValue("channel", (int)row.Channel);
            insert.Parameters.AddWithValue("template", row.TemplateKey);
            insert.Parameters.AddWithValue("recipient", row.Recipient);
            insert.Parameters.AddWithValue("status", (int)row.Status);
            insert.Parameters.AddWithValue("at", now);
            insert.Parameters.AddWithValue("key", (object?)row.IdempotencyKey ?? DBNull.Value);
            if (await insert.ExecuteNonQueryAsync(ct) == 0) return Map(row);
        }

        await PostgresRelayStore.EnqueueInTransactionAsync(connection, transaction, new RelayMessage(row.Id, SignalDestination.DestinationFor(r.Channel), null,
            JsonSerializer.SerializeToUtf8Bytes(new SignalJob(row.Id, tenantId, message)), new Dictionary<string, string>(), now, now, TenantId: tenantId), o.RelayTable, ct);
        return Map(row);
    }

    /// <summary>Checks the request and renders the tenant's template.</summary>
    private async Task<(string Tenant, RenderedMessage Message)> PrepareAsync(NotificationRequest r, CancellationToken ct)
    {
        var tenantId = tenant.RequireTenantId();
        var channel = _channels.GetValueOrDefault(r.Channel) ?? throw new ChannelNotConfiguredException(r.Channel);
        if (string.IsNullOrWhiteSpace(r.Recipient) || !channel.IsValidRecipient(r.Recipient)) throw new InvalidRecipientException(r.Channel, r.Recipient ?? "");
        Messages.CheckReplyTo(r);
        Messages.CheckAttachments(r);
        var template = await templates.ResolveAsync(r.TemplateKey, r.Channel, r.Locale, ct) ?? throw new TemplateNotFoundException(r.TemplateKey, r.Channel, r.Locale);
        return (tenantId, Messages.Render(renderer, template, r));
    }

    public async Task<NotificationRecord> SendAsync(NotificationRequest r, CancellationToken ct = default)
    {
        var tenantId = tenant.RequireTenantId();
        var channel = _channels.GetValueOrDefault(r.Channel) ?? throw new ChannelNotConfiguredException(r.Channel);
        if (string.IsNullOrWhiteSpace(r.Recipient) || !channel.IsValidRecipient(r.Recipient)) throw new InvalidRecipientException(r.Channel, r.Recipient ?? "");

        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        if (r.IdempotencyKey is not null && await db.Notifications.SingleOrDefaultAsync(n => n.IdempotencyKey == r.IdempotencyKey, ct) is { } existing)
            return Map(existing);

        Messages.CheckReplyTo(r);
        Messages.CheckAttachments(r);
        var template = await templates.ResolveAsync(r.TemplateKey, r.Channel, r.Locale, ct) ?? throw new TemplateNotFoundException(r.TemplateKey, r.Channel, r.Locale);
        var message = Messages.Render(renderer, template, r);

        var now = time.GetUtcNow();
        var row = new NotificationRow
        {
            Id = Guid.NewGuid(), TenantId = tenantId, Channel = r.Channel, TemplateKey = r.TemplateKey, Recipient = r.Recipient,
            Status = NotificationStatus.Queued, CreatedAt = now, UpdatedAt = now, IdempotencyKey = r.IdempotencyKey,
        };
        db.Notifications.Add(row);
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);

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
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var row = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<NotificationRecord>> ListAsync(NotificationQuery? q = null, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        q ??= new NotificationQuery();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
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
        using var scope = tenants.UseSystem(); // provider callbacks arrive without a tenant
        await using var unit = await units.OpenAsync(true, ct);
        var db = unit.Db;
        var row = await db.Notifications.SingleOrDefaultAsync(n => n.ProviderMessageId == providerMessageId, ct);
        if (row is null) return false;
        if (row.Status == NotificationStatus.Delivered && status != NotificationStatus.Failed) return true; // callbacks can arrive out of order/duplicated
        row.Status = status;
        row.Error = status == NotificationStatus.Failed ? error : null;
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
        return true;
    }

    internal static NotificationRecord Map(NotificationRow r) => new(r.Id, r.TenantId, r.Channel, r.TemplateKey, r.Recipient, r.Status, r.ProviderMessageId, r.Error, r.Attempts, r.CreatedAt, r.UpdatedAt, r.IdempotencyKey);
}

/// <summary>Checks and rendering shared by tenant and system sends.</summary>
internal static class Messages
{
    public static void CheckReplyTo(NotificationRequest r)
    {
        if (r.ReplyTo is null) return;
        if (r.Channel != NotificationChannelType.Email || r.ReplyTo.Length > 320 || r.ReplyTo.Any(char.IsControl)
            || !System.Net.Mail.MailAddress.TryCreate(r.ReplyTo, out var a) || a.Address != r.ReplyTo.Trim())
            throw new InvalidReplyToException(r.ReplyTo);
    }

    private static readonly System.Text.RegularExpressions.Regex MediaType = new(@"^[a-z0-9][a-z0-9!#$&^_.+-]{0,62}/[a-z0-9][a-z0-9!#$&^_.+-]{0,126}$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    public static void CheckAttachments(NotificationRequest r)
    {
        var files = r.Attachments ?? [];
        if (files.Count == 0) return;
        if (r.Channel != NotificationChannelType.Email) throw new InvalidAttachmentException("only e-mail carries files.");
        if (files.Count > NotificationAttachment.MaxCount) throw new InvalidAttachmentException($"at most {NotificationAttachment.MaxCount} files.");
        if (files.Sum(f => (long)(f.Content?.Length ?? 0)) > NotificationAttachment.MaxTotalBytes)
            throw new InvalidAttachmentException($"at most {NotificationAttachment.MaxTotalBytes / (1024 * 1024)} MB in all.");
        foreach (var f in files)
        {
            if (f.Content is null || f.Content.Length == 0) throw new InvalidAttachmentException("a file is empty.");
            if (string.IsNullOrWhiteSpace(f.FileName) || f.FileName.Length > NotificationAttachment.MaxFileNameLength
                || f.FileName.Any(c => char.IsControl(c) || c is '/' or '\\' or ':' or '"') || f.FileName.Trim() is "." or "..")
                throw new InvalidAttachmentException($"'{f.FileName}' is not a safe file name.");
            if (string.IsNullOrWhiteSpace(f.ContentType) || !MediaType.IsMatch(f.ContentType)) throw new InvalidAttachmentException($"'{f.ContentType}' is not a media type.");
        }
    }

    public static RenderedMessage Render(ITemplateRenderer renderer, NotificationTemplate template, NotificationRequest r) => new(r.Channel, r.Recipient,
        template.Subject is null ? null : renderer.Render(template.Subject, r.Data, html: false).ReplaceLineEndings(" "),
        renderer.Render(template.Body, r.Data, template.IsHtml), template.IsHtml,
        (r.Data ?? []).Where(kv => kv.Value is JsonValue).ToDictionary(kv => kv.Key, kv => kv.Value!.ToString()),
        string.IsNullOrWhiteSpace(r.SenderName) ? null : r.SenderName.ReplaceLineEndings(" ").Trim(), r.ReplyTo?.Trim(),
        r.Attachments is { Count: > 0 } files ? [.. files] : null);
}

/// <summary>Messages without a tenant (account e-mails): product templates, recorded in the system context.</summary>
internal sealed class SystemNotificationService(ISignalUnits units, ITemplateStore templates, ITemplateRenderer renderer, IRelayOutbox outbox,
    IEnumerable<INotificationChannel> channels, ITenantContextAccessor tenants, TimeProvider time) : ISystemNotificationService
{
    private readonly Dictionary<NotificationChannelType, INotificationChannel> _channels = channels.ToDictionary(c => c.Channel);

    public async Task<NotificationRecord> SendAsync(NotificationRequest r, CancellationToken ct = default)
    {
        if (r.Channel == NotificationChannelType.InApp) throw new ChannelNotConfiguredException(r.Channel); // an inbox belongs to a tenant
        var channel = _channels.GetValueOrDefault(r.Channel) ?? throw new ChannelNotConfiguredException(r.Channel);
        if (string.IsNullOrWhiteSpace(r.Recipient) || !channel.IsValidRecipient(r.Recipient)) throw new InvalidRecipientException(r.Channel, r.Recipient ?? "");
        Messages.CheckReplyTo(r);
        Messages.CheckAttachments(r);
        var store = templates as TemplateStore ?? throw new InvalidOperationException("System messages need Signal's template store.");
        var template = store.ResolveProduct(r.TemplateKey, r.Channel, r.Locale) ?? throw new TemplateNotFoundException(r.TemplateKey, r.Channel, r.Locale);
        var message = Messages.Render(renderer, template, r);

        const string system = ISystemNotificationService.SystemTenantId;
        using var scope = tenants.UseSystem(); // Bedrock opens system contexts only in an explicit system scope
        await using var unit = await units.OpenAsync(true, ct);
        var db = unit.Db;
        if (r.IdempotencyKey is not null
            && await db.Notifications.SingleOrDefaultAsync(n => n.TenantId == system && n.IdempotencyKey == r.IdempotencyKey, ct) is { } existing)
            return NotificationService.Map(existing);

        var now = time.GetUtcNow();
        var row = new NotificationRow
        {
            Id = Guid.NewGuid(), TenantId = system, Channel = r.Channel, TemplateKey = r.TemplateKey, Recipient = r.Recipient,
            Status = NotificationStatus.Queued, CreatedAt = now, UpdatedAt = now, IdempotencyKey = r.IdempotencyKey,
        };
        db.Notifications.Add(row);
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);

        await outbox.EnqueueAsync(new RelayEnvelope
        {
            Destination = SignalDestination.DestinationFor(r.Channel), MessageId = row.Id,
            Payload = JsonSerializer.SerializeToUtf8Bytes(new SignalJob(row.Id, system, message)),
        }, ct);
        return NotificationService.Map(row);
    }

    public async Task<NotificationRecord?> GetAsync(Guid notificationId, CancellationToken ct = default)
    {
        using var scope = tenants.UseSystem();
        await using var unit = await units.OpenAsync(true, ct);
        var row = await unit.Db.Notifications.SingleOrDefaultAsync(n => n.Id == notificationId && n.TenantId == ISystemNotificationService.SystemTenantId, ct);
        return row is null ? null : NotificationService.Map(row);
    }
}

/// <summary>Relay destination family <c>signal:{channel}</c>: one breaker and dead-letter queue per channel.</summary>
internal sealed class SignalDestination(ISignalUnits units, IEnumerable<INotificationChannel> channels, ITenantContextAccessor tenants, TimeProvider time,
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
        using var _ = IsSystem(job) ? tenants.UseSystem() : tenants.Use(job.TenantId);
        if (!_channels.TryGetValue(job.Message.Channel, out var channel)) throw new InvalidOperationException($"No {job.Message.Channel} channel is configured on this instance.");

        try
        {
            var result = await channel.SendAsync(job.Message, ct);
            await Update(job, m.Attempts, r => { r.Status = NotificationStatus.Sent; r.ProviderMessageId = result.ProviderMessageId; r.Error = null; }, ct);
        }
        catch (ChannelPermanentException ex)
        {
            await Update(job, m.Attempts, r => { r.Status = NotificationStatus.Failed; r.Error = ex.Message; }, CancellationToken.None);
            throw new RelayPermanentFailureException(ex.Message, ex);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await Update(job, m.Attempts, r => r.Error = $"{ex.GetType().Name}: {ex.Message}", CancellationToken.None); // still Queued; Relay retries
            throw;
        }
    }

    public async Task OnDeadLetteredAsync(RelayMessage m, string reason, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<SignalJob>(m.Payload);
        if (job is null) return;
        using var _ = IsSystem(job) ? tenants.UseSystem() : tenants.Use(job.TenantId);
        await Update(job, m.Attempts, r => { r.Status = NotificationStatus.Failed; r.Error = reason; }, ct);
    }

    private static bool IsSystem(SignalJob job) => job.TenantId == ISystemNotificationService.SystemTenantId;

    private async Task Update(SignalJob job, int attempts, Action<NotificationRow> change, CancellationToken ct)
    {
        var id = job.NotificationId;
        await using var unit = await units.OpenAsync(IsSystem(job), ct);
        var db = unit.Db;
        var row = await db.Notifications.SingleOrDefaultAsync(n => n.Id == id, ct);
        if (row is null) { logger.LogWarning("Notification {Id} vanished before its status could be updated", id); return; }
        if (row.Status == NotificationStatus.Delivered) return; // a provider callback already advanced it
        change(row);
        row.Attempts = Math.Max(row.Attempts, attempts);
        row.UpdatedAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
    }
}

internal sealed class InAppChannel(ISignalUnits units, ITenantContext tenant, TimeProvider time, IInboxNotifier? notifier = null) : INotificationChannel, IInbox
{
    public NotificationChannelType Channel => NotificationChannelType.InApp;
    public bool IsValidRecipient(string recipient) => !string.IsNullOrWhiteSpace(recipient) && recipient.Length <= 200;

    public async Task<ChannelSendResult> SendAsync(RenderedMessage m, CancellationToken ct)
    {
        var tenantId = tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var row = new InboxRow
        {
            Id = Guid.NewGuid(), TenantId = tenantId, UserId = m.Recipient, Title = m.Subject, Body = m.Body, CreatedAt = time.GetUtcNow(),
            DataJson = JsonSerializer.Serialize(m.Data),
        };
        db.Inbox.Add(row);
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
        if (notifier is not null)
            try { await notifier.NotifyAsync(tenantId, m.Recipient, Map(row), ct); } catch { /* realtime is best effort; the item is stored */ }
        return new ChannelSendResult(row.Id.ToString()); // in-app is "delivered" the moment it's stored
    }

    public async Task<IReadOnlyList<InboxItem>> ListAsync(string userId, bool unreadOnly = false, int skip = 0, int take = 50, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var q = db.Inbox.Where(i => i.UserId == userId);
        if (unreadOnly) q = q.Where(i => i.ReadAt == null);
        return [.. (await q.OrderByDescending(i => i.CreatedAt).Skip(Math.Max(0, skip)).Take(Math.Clamp(take, 1, 200)).ToListAsync(ct)).Select(Map)];
    }

    public async Task<int> CountUnreadAsync(string userId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        return await db.Inbox.CountAsync(i => i.UserId == userId && i.ReadAt == null, ct);
    }

    public async Task<bool> MarkReadAsync(string userId, Guid itemId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var row = await db.Inbox.SingleOrDefaultAsync(i => i.Id == itemId && i.UserId == userId, ct); // users can only touch their own items
        if (row is null) return false;
        row.ReadAt ??= time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
        return true;
    }

    public async Task<int> MarkAllReadAsync(string userId, CancellationToken ct = default)
    {
        tenant.RequireTenantId();
        await using var unit = await units.OpenAsync(false, ct);
        var db = unit.Db;
        var rows = await db.Inbox.Where(i => i.UserId == userId && i.ReadAt == null).ToListAsync(ct);
        foreach (var r in rows) r.ReadAt = time.GetUtcNow();
        await db.SaveChangesAsync(ct);
        await unit.CommitAsync(ct);
        return rows.Count;
    }

    private static InboxItem Map(InboxRow r) => new(r.Id, r.UserId, r.Title, r.Body, JsonSerializer.Deserialize<Dictionary<string, string>>(r.DataJson) ?? [], r.CreatedAt, r.ReadAt);
}
