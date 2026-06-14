using Microsoft.EntityFrameworkCore;
using Bedrock;

namespace Signal.Data;

public class TemplateRow : ITenantScoped
{
    public string TenantId { get; set; } = "";
    public string Key { get; set; } = "";
    public NotificationChannelType Channel { get; set; }
    public string Locale { get; set; } = "";
    public string? Subject { get; set; }
    public string Body { get; set; } = "";
    public bool IsHtml { get; set; }
}

public class NotificationRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public NotificationChannelType Channel { get; set; }
    public string TemplateKey { get; set; } = "";
    public string Recipient { get; set; } = "";
    public NotificationStatus Status { get; set; }
    public string? ProviderMessageId { get; set; }
    public string? Error { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public string? IdempotencyKey { get; set; }
}

public class InboxRow : ITenantScoped
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string? Title { get; set; }
    public string Body { get; set; } = "";
    public string DataJson { get; set; } = "{}";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

public sealed class SignalDb(DbContextOptions<SignalDb> options, ITenantContext tenant) : BedrockDbContext(options, tenant)
{
    public DbSet<TemplateRow> Templates => Set<TemplateRow>();
    public DbSet<NotificationRow> Notifications => Set<NotificationRow>();
    public DbSet<InboxRow> Inbox => Set<InboxRow>();

    protected override void OnModelCreating(ModelBuilder mb)
    {
        mb.Entity<TemplateRow>(e =>
        {
            e.ToTable("signal_templates"); e.HasKey(x => new { x.TenantId, x.Key, x.Channel, x.Locale });
            e.Property(x => x.Key).HasMaxLength(200); e.Property(x => x.Locale).HasMaxLength(35); e.Property(x => x.Subject).HasMaxLength(500);
        });
        mb.Entity<NotificationRow>(e =>
        {
            e.ToTable("signal_notifications"); e.HasKey(x => x.Id);
            e.Property(x => x.TemplateKey).HasMaxLength(200); e.Property(x => x.Recipient).HasMaxLength(320); e.Property(x => x.ProviderMessageId).HasMaxLength(200);
            e.HasIndex(x => new { x.TenantId, x.IdempotencyKey }).IsUnique().HasFilter("\"IdempotencyKey\" IS NOT NULL");
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => x.ProviderMessageId);
        });
        mb.Entity<InboxRow>(e =>
        {
            e.ToTable("signal_inbox"); e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.TenantId, x.UserId, x.CreatedAt });
        });
        base.OnModelCreating(mb);
    }

    public string GenerateSchemaScript() => this.GenerateScript();
}

/// <summary>Production binds to Bedrock; the system context serves provider callbacks that arrive without a tenant.</summary>
public interface ISignalDbFactory
{
    SignalDb CreateTenant();
    SignalDb CreateSystem();
}

internal sealed class BedrockSignalDbFactory(IBedrockDbContextFactory<SignalDb> inner) : ISignalDbFactory
{
    public SignalDb CreateTenant() => inner.CreateTenant();
    public SignalDb CreateSystem() => inner.CreateSystem();
}
