using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Bedrock;
using Relay;
using Signal.Channels;
using Signal.Data;

namespace Signal.Tests;

public sealed class FakeTime(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public void Advance(TimeSpan by) => Now += by;
}

internal sealed class InMemorySignalDb(InMemoryDatabaseRoot root, string name, ITenantContext ambient) : ISignalDbFactory
{
    private SignalDb Make(ITenantContext t) => new(new DbContextOptionsBuilder<SignalDb>().UseInMemoryDatabase(name, root).AddInterceptors(new TenantSaveChangesInterceptor(t)).Options, t);
    public SignalDb CreateTenant() => Make(ambient);
    // As Bedrock: a system context only inside an explicit system scope.
    public SignalDb CreateSystem() => ambient.IsSystem ? Make(FixedTenantContext.System) : throw new TenantViolationException("System contexts require ITenantContextAccessor.UseSystem().");
}

public sealed class FakeChannel(NotificationChannelType type) : INotificationChannel
{
    public NotificationChannelType Channel => type;
    public List<RenderedMessage> Sent { get; } = [];
    public Func<RenderedMessage, Exception?>? Fail { get; set; }
    public bool IsValidRecipient(string r) => r.Contains('@') || type != NotificationChannelType.Email;
    public Task<ChannelSendResult> SendAsync(RenderedMessage m, CancellationToken ct)
    {
        if (Fail?.Invoke(m) is { } ex) throw ex;
        Sent.Add(m);
        return Task.FromResult(new ChannelSendResult($"prov-{Sent.Count}"));
    }
}

public sealed class RecordingNotifier : IInboxNotifier
{
    public List<(string Tenant, string User, InboxItem Item)> Calls { get; } = [];
    public bool Throw { get; set; }
    public Task NotifyAsync(string tenantId, string userId, InboxItem item, CancellationToken ct = default)
    {
        if (Throw) throw new InvalidOperationException("pulse down");
        Calls.Add((tenantId, userId, item));
        return Task.CompletedTask;
    }
}

public sealed class Env : IAsyncDisposable
{
    public FakeTime Time { get; } = new(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
    public ServiceProvider Sp { get; }
    public FakeChannel Email { get; } = new(NotificationChannelType.Email);
    public FakeChannel Sms { get; } = new(NotificationChannelType.Sms);
    public ITenantContextAccessor Tenants => Sp.GetRequiredService<ITenantContextAccessor>();
    public INotificationService Notifications => Sp.GetRequiredService<INotificationService>();
    public INotificationStatus Status => Sp.GetRequiredService<INotificationStatus>();
    public ITemplateStore Templates => Sp.GetRequiredService<ITemplateStore>();
    public IRelayProcessor Processor => Sp.GetRequiredService<IRelayProcessor>();
    public IRelayAdmin RelayAdmin => Sp.GetRequiredService<IRelayAdmin>();
    public InMemoryRelayStore RelayStore => (InMemoryRelayStore)Sp.GetRequiredService<IRelayStore>();

    public Env(bool inApp = false, Action<IServiceCollection>? more = null)
    {
        var s = new ServiceCollection();
        s.AddLogging(b => b.SetMinimumLevel(LogLevel.None));
        s.AddSingleton<TimeProvider>(Time);
        var ambient = new AmbientTenantContext();
        s.AddSingleton(ambient); s.AddSingleton<ITenantContextAccessor>(ambient); s.AddSingleton<ITenantContext>(ambient);
        s.AddSingleton<ISignalDbFactory>(new InMemorySignalDb(new InMemoryDatabaseRoot(), Guid.NewGuid().ToString(), ambient));
        s.AddRelay(o => { o.WorkerId = "w"; o.MaxConcurrency = 1; o.MaxAttempts = 3; o.BaseDelay = TimeSpan.FromSeconds(10); o.CircuitFailureThreshold = 0; });
        s.AddSignal();
        s.AddSingleton<INotificationChannel>(Email);
        s.AddSingleton<INotificationChannel>(Sms);
        if (inApp) s.AddSignalInApp();
        more?.Invoke(s);
        Sp = s.BuildServiceProvider();
    }

    public async Task Seed(string tenant = "acme")
    {
        using var _ = Tenants.Use(tenant);
        await Templates.UpsertAsync(new NotificationTemplate("welcome", NotificationChannelType.Email, "", "Welcome, {{user.name}}!", "<p>Hi {{user.name}}</p>", true));
        await Templates.UpsertAsync(new NotificationTemplate("welcome", NotificationChannelType.Email, "fr", "Bienvenue, {{user.name}} !", "<p>Salut {{user.name}}</p>", true));
        await Templates.UpsertAsync(new NotificationTemplate("otp", NotificationChannelType.Sms, "", null, "Your code is {{code}}"));
        await Templates.UpsertAsync(new NotificationTemplate("ping", NotificationChannelType.InApp, "", "Ping", "You have {{n}} new items"));
    }

    public static NotificationRequest Welcome(string to = "ada@example.com", string name = "Ada", string? locale = null, string? key = null)
        => new() { Channel = NotificationChannelType.Email, TemplateKey = "welcome", Recipient = to, Locale = locale, IdempotencyKey = key, Data = new JsonObject { ["user"] = new JsonObject { ["name"] = name } } };

    public async Task Drain() { for (var i = 0; i < 10; i++) if (await Processor.ProcessOnceAsync() == 0) break; }
    public ValueTask DisposeAsync() => Sp.DisposeAsync();
}

public class TemplateAndRenderingTests
{
    private readonly SimpleTemplateRenderer _r = new();

    [Fact]
    public void Renderer_substitutes_paths_encodes_html_and_supports_raw()
    {
        var data = new JsonObject { ["user"] = new JsonObject { ["name"] = "<Ada & Co>" }, ["items"] = new JsonArray("a", "b"), ["n"] = 3, ["ok"] = true, ["markup"] = "<b>x</b>" };
        Assert.Equal("Hi <Ada & Co> #3 b true", _r.Render("Hi {{user.name}} #{{n}} {{items.1}} {{ ok }}", data, html: false));
        Assert.Equal("<p>Hi &lt;Ada &amp; Co&gt;</p>", _r.Render("<p>Hi {{user.name}}</p>", data, html: true));
        Assert.Equal("<b>x</b>|&lt;b&gt;x&lt;/b&gt;", _r.Render("{{{markup}}}|{{markup}}", data, html: true));
    }

    [Fact]
    public void Missing_variables_fail_loudly_instead_of_sending_blanks()
    {
        var ex = Assert.Throws<MissingTemplateVariableException>(() => _r.Render("Hello {{user.name}}", new JsonObject(), false));
        Assert.Contains("user.name", ex.Message);
        Assert.Throws<MissingTemplateVariableException>(() => _r.Render("{{x}}", null, false));
    }

    [Fact]
    public async Task Product_templates_serve_tenants_without_their_own_and_tenants_override_them()
    {
        await using var env = new Env(more: s => s
            .AddSignalTemplate(new NotificationTemplate("alert", NotificationChannelType.Email, "", "Alert: {{title}}", "{{title}}"))
            .AddSignalTemplate(new NotificationTemplate("alert", NotificationChannelType.Email, "et", "Teade: {{title}}", "{{title}}")));
        using (env.Tenants.Use("acme"))
        {
            Assert.Equal("Teade: {{title}}", (await env.Templates.ResolveAsync("alert", NotificationChannelType.Email, "et-EE"))!.Subject);
            Assert.Equal("Alert: {{title}}", (await env.Templates.ResolveAsync("alert", NotificationChannelType.Email, "de"))!.Subject);
            Assert.Empty(await env.Templates.ListAsync());   // the tenant's own only

            await env.Templates.UpsertAsync(new NotificationTemplate("alert", NotificationChannelType.Email, "", "Acme alert: {{title}}", "{{title}}"));
            Assert.Equal("Acme alert: {{title}}", (await env.Templates.ResolveAsync("alert", NotificationChannelType.Email, "de"))!.Subject);
            Assert.Equal([NotificationChannelType.Email, NotificationChannelType.Sms], env.Notifications.Channels.Order());
        }
    }

    [Fact]
    public async Task Templates_resolve_by_locale_with_language_and_invariant_fallback_and_are_tenant_owned()
    {
        await using var env = new Env();
        await env.Seed("acme");
        using (env.Tenants.Use("acme"))
        {
            Assert.Equal("fr", (await env.Templates.ResolveAsync("welcome", NotificationChannelType.Email, "fr-CA"))!.Locale);   // fr-CA → fr
            Assert.Equal("fr", (await env.Templates.ResolveAsync("welcome", NotificationChannelType.Email, "FR_fr"))!.Locale);
            Assert.Equal("", (await env.Templates.ResolveAsync("welcome", NotificationChannelType.Email, "de"))!.Locale);        // → invariant
            Assert.Equal("", (await env.Templates.ResolveAsync("welcome", NotificationChannelType.Email, null))!.Locale);
            Assert.Null(await env.Templates.ResolveAsync("welcome", NotificationChannelType.Sms, null));                        // channel-specific
            Assert.Equal(4, (await env.Templates.ListAsync()).Count);

            await env.Templates.UpsertAsync(new NotificationTemplate("welcome", NotificationChannelType.Email, "", "New subject", "New body")); // update in place
            Assert.Equal("New subject", (await env.Templates.ResolveAsync("welcome", NotificationChannelType.Email, null))!.Subject);
            Assert.Equal(4, (await env.Templates.ListAsync()).Count);
            Assert.True(await env.Templates.DeleteAsync("welcome", NotificationChannelType.Email, "fr"));
            Assert.False(await env.Templates.DeleteAsync("welcome", NotificationChannelType.Email, "fr"));
        }
        using (env.Tenants.Use("globex")) Assert.Empty(await env.Templates.ListAsync());
        await Assert.ThrowsAsync<TenantContextMissingException>(() => env.Templates.ListAsync());
    }
}

public class SendingTests
{
    [Fact]
    public async Task Send_renders_queues_delivers_via_the_channel_and_records_status()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");

        var queued = await env.Notifications.SendAsync(Env.Welcome());
        Assert.Equal((NotificationStatus.Queued, NotificationChannelType.Email, "welcome", "ada@example.com"), (queued.Status, queued.Channel, queued.TemplateKey, queued.Recipient));
        Assert.Equal(1, (await env.RelayAdmin.GetStatsAsync()).Pending);

        await env.Drain();

        var msg = Assert.Single(env.Email.Sent);
        Assert.Equal(("Welcome, Ada!", "<p>Hi Ada</p>", true), (msg.Subject, msg.Body, msg.IsHtml));
        var done = (await env.Status.GetAsync(queued.Id))!;
        Assert.Equal((NotificationStatus.Sent, "prov-1", 1), (done.Status, done.ProviderMessageId, done.Attempts));
        Assert.Equal(0, (await env.RelayAdmin.GetStatsAsync()).Pending);
    }

    [Fact]
    public async Task Rendering_happens_at_send_time_and_uses_locale_and_html_escaping()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        await env.Notifications.SendAsync(Env.Welcome(name: "<script>", locale: "fr-CA"));
        await env.Templates.UpsertAsync(new NotificationTemplate("welcome", NotificationChannelType.Email, "fr", "CHANGED", "CHANGED")); // edited after queuing
        await env.Drain();
        Assert.Equal(("Bienvenue, <script> !", "<p>Salut &lt;script&gt;</p>"), (env.Email.Sent[0].Subject, env.Email.Sent[0].Body)); // the queued content is what was rendered then
    }

    [Fact]
    public async Task Bad_requests_are_rejected_before_anything_is_queued()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");

        await Assert.ThrowsAsync<InvalidRecipientException>(() => env.Notifications.SendAsync(Env.Welcome(to: "not-an-email")));
        await Assert.ThrowsAsync<TemplateNotFoundException>(() => env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.Email, TemplateKey = "nope", Recipient = "a@b.co" }));
        await Assert.ThrowsAsync<MissingTemplateVariableException>(() => env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.Email, TemplateKey = "welcome", Recipient = "a@b.co", Data = new JsonObject() }));
        await Assert.ThrowsAsync<ChannelNotConfiguredException>(() => env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.Push, TemplateKey = "x", Recipient = "tok" }));
        Assert.Equal(0, (await env.RelayAdmin.GetStatsAsync()).Pending);
        Assert.Empty(await env.Status.ListAsync());
    }

    [Fact]
    public async Task Idempotency_key_prevents_duplicate_sends()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        var a = await env.Notifications.SendAsync(Env.Welcome(key: "signup-42"));
        var b = await env.Notifications.SendAsync(Env.Welcome(key: "signup-42"));
        Assert.Equal(a.Id, b.Id);
        await env.Drain();
        Assert.Single(env.Email.Sent);
    }

    [Fact]
    public async Task Transient_failures_stay_queued_and_retry_then_succeed()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        var failures = 1;
        env.Email.Fail = _ => failures-- > 0 ? new HttpRequestException("timeout") : null;
        var n = await env.Notifications.SendAsync(Env.Welcome());

        await env.Processor.ProcessOnceAsync();
        var mid = (await env.Status.GetAsync(n.Id))!;
        Assert.Equal((NotificationStatus.Queued, 1), (mid.Status, mid.Attempts));
        Assert.Contains("timeout", mid.Error);

        env.Time.Advance(TimeSpan.FromMinutes(1));
        await env.Drain();
        var done = (await env.Status.GetAsync(n.Id))!;
        Assert.Equal((NotificationStatus.Sent, null, 2), (done.Status, done.Error, done.Attempts));
    }

    [Fact]
    public async Task Permanent_failures_and_exhausted_retries_mark_the_notification_failed()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");

        env.Email.Fail = _ => new ChannelPermanentException("mailbox does not exist");
        var perm = await env.Notifications.SendAsync(Env.Welcome(to: "gone@example.com"));
        await env.Processor.ProcessOnceAsync();
        var p = (await env.Status.GetAsync(perm.Id))!;
        Assert.Equal((NotificationStatus.Failed, "mailbox does not exist"), (p.Status, p.Error));
        Assert.Single(await env.RelayAdmin.ListDeadLettersAsync());

        env.Email.Fail = _ => new IOException("connection reset");
        var tired = await env.Notifications.SendAsync(Env.Welcome(to: "slow@example.com"));
        for (var i = 0; i < 3; i++) { await env.Processor.ProcessOnceAsync(); env.Time.Advance(TimeSpan.FromMinutes(5)); }
        var t = (await env.Status.GetAsync(tired.Id))!;
        Assert.Equal(NotificationStatus.Failed, t.Status);
        Assert.Contains("connection reset", t.Error);
        Assert.Equal(3, t.Attempts);
    }

    [Fact]
    public async Task Provider_callbacks_advance_status_across_tenants_and_tolerate_duplicates_and_ordering()
    {
        await using var env = new Env();
        await env.Seed("acme"); await env.Seed("globex");
        Guid a, g;
        using (env.Tenants.Use("acme")) { a = (await env.Notifications.SendAsync(Env.Welcome())).Id; }
        using (env.Tenants.Use("globex")) { g = (await env.Notifications.SendAsync(Env.Welcome(to: "g@example.com"))).Id; }
        await env.Drain();   // prov-1 → acme, prov-2 → globex

        // the webhook endpoint has no tenant context
        Assert.True(await env.Status.RecordProviderStatusAsync("prov-1", NotificationStatus.Delivered));
        Assert.True(await env.Status.RecordProviderStatusAsync("prov-1", NotificationStatus.Delivered));           // duplicate
        Assert.True(await env.Status.RecordProviderStatusAsync("prov-1", NotificationStatus.Sent));                // late "sent" after "delivered": ignored
        Assert.True(await env.Status.RecordProviderStatusAsync("prov-2", NotificationStatus.Failed, "bounced"));
        Assert.False(await env.Status.RecordProviderStatusAsync("unknown", NotificationStatus.Delivered));

        using (env.Tenants.Use("acme")) Assert.Equal(NotificationStatus.Delivered, (await env.Status.GetAsync(a))!.Status);
        using (env.Tenants.Use("globex")) { var r = (await env.Status.GetAsync(g))!; Assert.Equal((NotificationStatus.Failed, "bounced"), (r.Status, r.Error)); }
    }

    [Fact]
    public async Task Status_is_queryable_and_strictly_tenant_scoped()
    {
        await using var env = new Env();
        await env.Seed("acme"); await env.Seed("globex");
        Guid acme;
        using (env.Tenants.Use("acme"))
        {
            acme = (await env.Notifications.SendAsync(Env.Welcome(to: "a@x.co"))).Id;
            await env.Notifications.SendAsync(Env.Welcome(to: "b@x.co"));
            await env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.Sms, TemplateKey = "otp", Recipient = "+15551234567", Data = new JsonObject { ["code"] = "123456" } });
        }
        using (env.Tenants.Use("globex")) await env.Notifications.SendAsync(Env.Welcome(to: "g@x.co"));
        await env.Drain();

        using (env.Tenants.Use("acme"))
        {
            Assert.Equal(3, (await env.Status.ListAsync()).Count);
            Assert.Equal(2, (await env.Status.ListAsync(new NotificationQuery { Channel = NotificationChannelType.Email })).Count);
            Assert.Single(await env.Status.ListAsync(new NotificationQuery { Recipient = "a@x.co" }));
            Assert.Single(await env.Status.ListAsync(new NotificationQuery { TemplateKey = "otp", Status = NotificationStatus.Sent }));
            Assert.Equal(2, (await env.Status.ListAsync(new NotificationQuery { Take = 2 })).Count);
        }
        using (env.Tenants.Use("globex"))
        {
            Assert.Null(await env.Status.GetAsync(acme));
            Assert.Equal(["g@x.co"], (await env.Status.ListAsync()).Select(n => n.Recipient));
        }
    }

    [Fact]
    public async Task Sms_uses_plain_text_templates_without_subject()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        await env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.Sms, TemplateKey = "otp", Recipient = "+15551234567", Data = new JsonObject { ["code"] = "<9>" } });
        await env.Drain();
        Assert.Equal((null, "Your code is <9>", false), (env.Sms.Sent[0].Subject, env.Sms.Sent[0].Body, env.Sms.Sent[0].IsHtml)); // not HTML-encoded for plain text
    }
}

public class InAppTests
{
    [Fact]
    public async Task In_app_notifications_land_in_the_users_inbox_with_unread_tracking()
    {
        var notifier = new RecordingNotifier();
        await using var env = new Env(inApp: true, more: s => s.AddSingleton<IInboxNotifier>(notifier));
        await env.Seed();
        var inbox = env.Sp.GetRequiredService<IInbox>();
        using var _ = env.Tenants.Use("acme");

        foreach (var n in new[] { 1, 2 })
        {
            await env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.InApp, TemplateKey = "ping", Recipient = "user-1", Data = new JsonObject { ["n"] = n } });
            await env.Drain();
            env.Time.Advance(TimeSpan.FromSeconds(1)); // distinct creation times ⇒ newest first is well-defined
        }
        await env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.InApp, TemplateKey = "ping", Recipient = "user-2", Data = new JsonObject { ["n"] = 9 } });
        await env.Drain();

        Assert.Equal(2, await inbox.CountUnreadAsync("user-1"));
        var items = await inbox.ListAsync("user-1");
        Assert.Equal(["You have 2 new items", "You have 1 new items"], items.Select(i => i.Body));
        Assert.Equal("Ping", items[0].Title);
        Assert.Equal(3, notifier.Calls.Count);
        Assert.Equal(("acme", "user-1"), (notifier.Calls[0].Tenant, notifier.Calls[0].User));

        Assert.False(await inbox.MarkReadAsync("user-2", items[0].Id));                    // can't touch someone else's item
        Assert.True(await inbox.MarkReadAsync("user-1", items[0].Id));
        Assert.Equal(1, await inbox.CountUnreadAsync("user-1"));
        Assert.Single(await inbox.ListAsync("user-1", unreadOnly: true));
        Assert.Equal(1, await inbox.MarkAllReadAsync("user-1"));
        Assert.Equal(0, await inbox.CountUnreadAsync("user-1"));
        Assert.Equal(1, await inbox.CountUnreadAsync("user-2"));

        var status = await env.Status.ListAsync(new NotificationQuery { Channel = NotificationChannelType.InApp });
        Assert.All(status, s => Assert.Equal(NotificationStatus.Sent, s.Status));
    }

    [Fact]
    public async Task Inbox_is_tenant_scoped_and_a_failing_realtime_hook_does_not_lose_the_item()
    {
        var notifier = new RecordingNotifier { Throw = true };
        await using var env = new Env(inApp: true, more: s => s.AddSingleton<IInboxNotifier>(notifier));
        await env.Seed("acme"); await env.Seed("globex");
        var inbox = env.Sp.GetRequiredService<IInbox>();
        using (env.Tenants.Use("acme")) await env.Notifications.SendAsync(new NotificationRequest { Channel = NotificationChannelType.InApp, TemplateKey = "ping", Recipient = "u", Data = new JsonObject { ["n"] = 1 } });
        await env.Drain();
        using (env.Tenants.Use("acme")) Assert.Single(await inbox.ListAsync("u"));
        using (env.Tenants.Use("globex")) Assert.Empty(await inbox.ListAsync("u"));
    }
}

public class ProviderAdapterTests
{
    private sealed class Http(Func<HttpRequestMessage, string, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<(HttpRequestMessage Req, string Body)> Seen { get; } = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct)
        {
            var body = r.Content is null ? "" : await r.Content.ReadAsStringAsync(ct);
            Seen.Add((r, body));
            return respond(r, body);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode c, string json) => new(c) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static RenderedMessage Msg(NotificationChannelType c, string to, string? subject = "Subj", string body = "Body") => new(c, to, subject, body, false, new Dictionary<string, string> { ["orderId"] = "o1" });

    // ---- SMTP ----
    private sealed class FakeSmtp : ISmtpTransport
    {
        public List<MailMessage> Sent { get; } = [];
        public Exception? Throw { get; set; }
        public Task SendAsync(MailMessage m, CancellationToken ct) { if (Throw is not null) throw Throw; Sent.Add(m); return Task.CompletedTask; }
    }

    private static readonly SmtpOptions Smtp = new() { Host = "smtp.test", FromAddress = "no-reply@app.example", FromName = "App", SesConfigurationSet = "events" };

    [Fact]
    public async Task Smtp_builds_a_safe_message_and_returns_its_message_id()
    {
        var t = new FakeSmtp();
        var result = await new SmtpEmailChannel(Smtp, t).SendAsync(Msg(NotificationChannelType.Email, "ada@example.com", "Hello\r\nBcc: evil@x.co"), default);
        var mail = t.Sent.Single();
        Assert.Equal(("ada@example.com", "no-reply@app.example", "Hello Bcc: evil@x.co"), (mail.To[0].Address, mail.From!.Address, mail.Subject)); // CR/LF can't inject headers
        Assert.Equal(result.ProviderMessageId, mail.Headers["Message-ID"]);
        Assert.EndsWith("@app.example>", result.ProviderMessageId);
        Assert.Equal("events", mail.Headers["X-SES-CONFIGURATION-SET"]);
    }

    [Fact]
    public async Task Smtp_error_mapping_and_recipient_validation()
    {
        var t = new FakeSmtp();
        var ch = new SmtpEmailChannel(Smtp, t);
        t.Throw = new SmtpFailedRecipientException(SmtpStatusCode.MailboxUnavailable, "ada@example.com");
        await Assert.ThrowsAsync<ChannelPermanentException>(() => ch.SendAsync(Msg(NotificationChannelType.Email, "ada@example.com"), default));
        t.Throw = new SmtpException(SmtpStatusCode.MailboxNameNotAllowed);
        await Assert.ThrowsAsync<ChannelPermanentException>(() => ch.SendAsync(Msg(NotificationChannelType.Email, "ada@example.com"), default));
        t.Throw = new SmtpException(SmtpStatusCode.ServiceNotAvailable);
        await Assert.ThrowsAsync<SmtpException>(() => ch.SendAsync(Msg(NotificationChannelType.Email, "ada@example.com"), default));   // transient: Relay retries
        await Assert.ThrowsAsync<ChannelPermanentException>(() => new SmtpEmailChannel(Smtp, new FakeSmtp()).SendAsync(Msg(NotificationChannelType.Email, "bad address"), default));

        Assert.True(ch.IsValidRecipient("ada@example.com"));
        Assert.All(new[] { "ada", "ada@", "a b@c.co", "ada@example.com\r\nBcc: x@y.z", "Ada <ada@example.com>", "" }, r => Assert.False(ch.IsValidRecipient(r)));
    }

    // ---- Twilio ----
    private static readonly TwilioOptions Tw = new() { AccountSid = "AC123", AuthToken = "secret", From = "+15550000000", StatusCallback = new Uri("https://app.example/twilio/status") };

    [Fact]
    public async Task Twilio_posts_form_fields_with_basic_auth_and_returns_the_message_sid()
    {
        var h = new Http((_, _) => Json(HttpStatusCode.Created, """{"sid":"SM999","status":"queued"}"""));
        var result = await new TwilioSmsChannel(new HttpClient(h), Tw).SendAsync(Msg(NotificationChannelType.Sms, "+15551234567", null, "Your code is 1"), default);

        Assert.Equal("SM999", result.ProviderMessageId);
        var (req, body) = h.Seen.Single();
        Assert.Equal("https://api.twilio.com/2010-04-01/Accounts/AC123/Messages.json", req.RequestUri!.ToString());
        Assert.Equal("Basic " + Convert.ToBase64String("AC123:secret"u8.ToArray()), req.Headers.Authorization!.ToString());
        Assert.Contains("To=%2B15551234567", body); Assert.Contains("From=%2B15550000000", body); Assert.Contains("Body=Your+code+is+1", body); Assert.Contains("StatusCallback=", body);

        var svc = new Http((_, _) => Json(HttpStatusCode.Created, """{"sid":"SM1"}"""));
        await new TwilioSmsChannel(new HttpClient(svc), new TwilioOptions { AccountSid = "AC", AuthToken = "t", MessagingServiceSid = "MG1" }).SendAsync(Msg(NotificationChannelType.Sms, "+15551234567"), default);
        Assert.Contains("MessagingServiceSid=MG1", svc.Seen[0].Body);
        Assert.DoesNotContain("From=", svc.Seen[0].Body);
    }

    [Fact]
    public async Task Twilio_classifies_errors()
    {
        static TwilioSmsChannel With(HttpStatusCode c, string json) => new(new HttpClient(new Http((_, _) => Json(c, json))), Tw);
        var ex = await Assert.ThrowsAsync<ChannelPermanentException>(() => With(HttpStatusCode.BadRequest, """{"code":21211,"message":"Invalid 'To' Phone Number"}""").SendAsync(Msg(NotificationChannelType.Sms, "+15551234567"), default));
        Assert.Contains("21211", ex.Message);
        foreach (var status in new[] { HttpStatusCode.TooManyRequests, HttpStatusCode.InternalServerError, HttpStatusCode.Unauthorized, HttpStatusCode.ServiceUnavailable })
            await Assert.ThrowsAsync<HttpRequestException>(() => With(status, "{}").SendAsync(Msg(NotificationChannelType.Sms, "+15551234567"), default)); // transient / config problem: retry

        var ch = With(HttpStatusCode.OK, "{}");
        Assert.True(ch.IsValidRecipient("+15551234567"));
        Assert.All(new[] { "15551234567", "+0123456", "+1 555 123", "555-1234", "+1555123456789012" }, r => Assert.False(ch.IsValidRecipient(r)));
    }

    // ---- FCM ----
    private static (string SaJson, RSA Rsa) ServiceAccount()
    {
        var rsa = RSA.Create(2048);
        var json = new JsonObject { ["client_email"] = "svc@proj.iam.gserviceaccount.com", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(), ["token_uri"] = "https://oauth.test/token" }.ToJsonString();
        return (json, rsa);
    }

    [Fact]
    public async Task Fcm_authenticates_with_a_signed_service_account_jwt_caches_the_token_and_sends_v1_messages()
    {
        var (sa, rsa) = ServiceAccount();
        var time = new FakeTime(new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero));
        var tokenCalls = 0;
        var h = new Http((req, body) => req.RequestUri!.Host == "oauth.test"
            ? Json(HttpStatusCode.OK, $$"""{"access_token":"ya29.token{{++tokenCalls}}","expires_in":3600}""")
            : Json(HttpStatusCode.OK, """{"name":"projects/proj/messages/0:123"}"""));
        var ch = new FcmPushChannel(new HttpClient(h), new FcmOptions { ProjectId = "proj", ServiceAccountJson = sa }, time);

        var result = await ch.SendAsync(Msg(NotificationChannelType.Push, "device-token-abcdefghijklmnop", "Title", "Hello"), default);
        await ch.SendAsync(Msg(NotificationChannelType.Push, "device-token-abcdefghijklmnop"), default);

        Assert.Equal("projects/proj/messages/0:123", result.ProviderMessageId);
        Assert.Equal(1, tokenCalls);                                                              // token cached for the second send

        // the OAuth assertion is a real RS256 JWT that the public key verifies
        var form = h.Seen[0].Body;
        Assert.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer", form);
        var jwt = Uri.UnescapeDataString(form.Split("assertion=")[1]);
        var parts = jwt.Split('.');
        static byte[] Unb64(string s) => Convert.FromBase64String(s.Replace('-', '+').Replace('_', '/').PadRight((s.Length + 3) / 4 * 4, '='));
        Assert.True(rsa.VerifyData(Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), Unb64(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        var claims = JsonNode.Parse(Unb64(parts[1]))!;
        Assert.Equal(("svc@proj.iam.gserviceaccount.com", "https://oauth.test/token", "https://www.googleapis.com/auth/firebase.messaging"), (claims["iss"]!.GetValue<string>(), claims["aud"]!.GetValue<string>(), claims["scope"]!.GetValue<string>()));
        Assert.Equal(3600, claims["exp"]!.GetValue<long>() - claims["iat"]!.GetValue<long>());

        var (send, sendBody) = h.Seen[1];
        Assert.Equal("https://fcm.googleapis.com/v1/projects/proj/messages:send", send.RequestUri!.ToString());
        Assert.Equal("Bearer ya29.token1", send.Headers.Authorization!.ToString());
        var m = JsonNode.Parse(sendBody)!["message"]!;
        Assert.Equal(("device-token-abcdefghijklmnop", "Title", "Hello", "o1"), (m["token"]!.GetValue<string>(), m["notification"]!["title"]!.GetValue<string>(), m["notification"]!["body"]!.GetValue<string>(), m["data"]!["orderId"]!.GetValue<string>()));

        time.Advance(TimeSpan.FromMinutes(59));                                                   // within a minute of expiry ⇒ refresh
        await ch.SendAsync(Msg(NotificationChannelType.Push, "device-token-abcdefghijklmnop"), default);
        Assert.Equal(2, tokenCalls);
    }

    [Fact]
    public async Task Fcm_classifies_errors_and_drops_the_cached_token_on_401()
    {
        var (sa, _) = ServiceAccount();
        var tokens = 0;
        HttpResponseMessage Respond(HttpRequestMessage r, string _)
            => r.RequestUri!.Host == "oauth.test" ? Json(HttpStatusCode.OK, $$"""{"access_token":"t{{++tokens}}","expires_in":3600}""")
             : r.Headers.Authorization!.Parameter == "t1" ? Json(HttpStatusCode.Unauthorized, """{"error":{"status":"UNAUTHENTICATED","message":"expired"}}""")
             : Json(HttpStatusCode.NotFound, """{"error":{"status":"NOT_FOUND","message":"Requested entity was not found.","details":[{"errorCode":"UNREGISTERED"}]}}""");
        var ch = new FcmPushChannel(new HttpClient(new Http(Respond)), new FcmOptions { ProjectId = "p", ServiceAccountJson = sa });
        var msg = Msg(NotificationChannelType.Push, "device-token-abcdefghijklmnop");

        await Assert.ThrowsAsync<HttpRequestException>(() => ch.SendAsync(msg, default));      // 401 → transient, token dropped
        var perm = await Assert.ThrowsAsync<ChannelPermanentException>(() => ch.SendAsync(msg, default)); // fresh token; device unregistered → permanent
        Assert.Contains("UNREGISTERED", perm.Message);
        Assert.Equal(2, tokens);

        var unavailable = new FcmPushChannel(new HttpClient(new Http((r, _) => r.RequestUri!.Host == "oauth.test" ? Json(HttpStatusCode.OK, """{"access_token":"t","expires_in":3600}""")
            : Json(HttpStatusCode.ServiceUnavailable, """{"error":{"status":"UNAVAILABLE","message":"try later"}}"""))), new FcmOptions { ProjectId = "p", ServiceAccountJson = sa });
        await Assert.ThrowsAsync<HttpRequestException>(() => unavailable.SendAsync(msg, default));
        Assert.True(ch.IsValidRecipient("device-token-abcdefghijklmnop"));
        Assert.False(ch.IsValidRecipient("short"));
    }
}

public class SchemaTests
{
    [Fact]
    public void Schema_script_is_rls_protected()
    {
        var options = new DbContextOptionsBuilder<SignalDb>().UseNpgsql("Host=localhost;Database=x").Options;
        using var db = new SignalDb(options, new FixedTenantContext("t"));
        var script = db.GenerateSchemaScript();
        foreach (var table in new[] { "signal_templates", "signal_notifications", "signal_inbox" })
            Assert.Contains($"ALTER TABLE \"public\".\"{table}\" FORCE ROW LEVEL SECURITY", script);
    }
}

public class SystemMessageTests
{
    private static readonly NotificationTemplate Reset = new("account.password_reset", NotificationChannelType.Email, "", "Reset your password", "<a href=\"{{link}}\">Reset</a>", true);
    private static readonly NotificationTemplate ResetEt = new("account.password_reset", NotificationChannelType.Email, "et", "Lähtesta parool", "<a href=\"{{link}}\">Lähtesta</a>", true);

    private static Env Make() => new(more: s => { s.AddSignalTemplate(Reset); s.AddSignalTemplate(ResetEt); });

    private static NotificationRequest ResetFor(string to = "ada@example.com", string? locale = null, string? key = null) => new()
    {
        Channel = NotificationChannelType.Email, TemplateKey = "account.password_reset", Recipient = to, Locale = locale, IdempotencyKey = key,
        Data = new JsonObject { ["link"] = "https://app.test/reset?t=1" },
    };

    [Fact]
    public async Task A_system_message_is_sent_without_a_tenant_from_the_product_template_and_tracked_apart_from_tenants()
    {
        await using var env = Make();
        var system = env.Sp.GetRequiredService<ISystemNotificationService>();

        var queued = await system.SendAsync(ResetFor(locale: "et-EE"));
        Assert.Equal((ISystemNotificationService.SystemTenantId, NotificationStatus.Queued), (queued.TenantId, queued.Status));
        await env.Drain();

        var msg = Assert.Single(env.Email.Sent);
        Assert.Equal(("Lähtesta parool", "<a href=\"https://app.test/reset?t=1\">Lähtesta</a>"), (msg.Subject, msg.Body));
        Assert.Equal(NotificationStatus.Sent, (await system.GetAsync(queued.Id))!.Status);

        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        Assert.Empty(await env.Status.ListAsync());                 // a tenant never sees system messages
        Assert.Null(await env.Status.GetAsync(queued.Id));
    }

    [Fact]
    public async Task System_messages_are_idempotent_by_key_and_never_use_a_tenants_template()
    {
        await using var env = Make();
        var system = env.Sp.GetRequiredService<ISystemNotificationService>();
        using (env.Tenants.Use("acme"))
            await env.Templates.UpsertAsync(new NotificationTemplate("account.password_reset", NotificationChannelType.Email, "", "TENANT", "TENANT"));

        var a = await system.SendAsync(ResetFor(key: "reset-1"));
        var b = await system.SendAsync(ResetFor(key: "reset-1"));
        Assert.Equal(a.Id, b.Id);
        await env.Drain();
        Assert.Equal("Reset your password", Assert.Single(env.Email.Sent).Subject);
    }

    [Fact]
    public async Task System_messages_refuse_in_app_unknown_templates_and_bad_recipients()
    {
        await using var env = new Env(inApp: true, more: s => s.AddSignalTemplate(Reset));
        var system = env.Sp.GetRequiredService<ISystemNotificationService>();
        await Assert.ThrowsAsync<ChannelNotConfiguredException>(() => system.SendAsync(new NotificationRequest { Channel = NotificationChannelType.InApp, TemplateKey = "x", Recipient = "u1" }));
        await Assert.ThrowsAsync<TemplateNotFoundException>(() => system.SendAsync(new NotificationRequest { Channel = NotificationChannelType.Email, TemplateKey = "nope", Recipient = "a@b.co" }));
        await Assert.ThrowsAsync<InvalidRecipientException>(() => system.SendAsync(ResetFor(to: "not-an-email")));
        Assert.Equal(0, (await env.RelayAdmin.GetStatsAsync()).Pending);
    }

    [Fact]
    public async Task Sender_name_and_reply_to_travel_with_the_message_and_reach_the_smtp_headers()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        var request = Env.Welcome();
        await env.Notifications.SendAsync(new NotificationRequest
        {
            Channel = request.Channel, TemplateKey = request.TemplateKey, Recipient = request.Recipient, Data = request.Data,
            SenderName = "Acme OÜ via Example\r\nBcc: x@y.z", ReplyTo = "support+t42@mail.test",
        });
        await env.Drain();
        var msg = Assert.Single(env.Email.Sent);
        Assert.Equal(("Acme OÜ via Example Bcc: x@y.z", "support+t42@mail.test"), (msg.SenderName, msg.ReplyTo)); // no header injection

        var smtp = new SmtpEmailChannel(new SmtpOptions { Host = "smtp.test", FromAddress = "no-reply@mail.test", FromName = "Example" }, new CapturingSmtp(out var sent));
        await smtp.SendAsync(msg, default);
        Assert.Equal(("no-reply@mail.test", "Acme OÜ via Example Bcc: x@y.z", "support+t42@mail.test"), (sent[0].From!.Address, sent[0].From!.DisplayName, sent[0].ReplyToList.Single().Address));
        await smtp.SendAsync(msg with { SenderName = null, ReplyTo = null }, default);
        Assert.Equal(("Example", 0), (sent[1].From!.DisplayName, sent[1].ReplyToList.Count));

        await Assert.ThrowsAsync<InvalidReplyToException>(() => env.Notifications.SendAsync(new NotificationRequest
            { Channel = request.Channel, TemplateKey = request.TemplateKey, Recipient = request.Recipient, Data = request.Data, ReplyTo = "nope" }));
        await Assert.ThrowsAsync<InvalidReplyToException>(() => env.Notifications.SendAsync(new NotificationRequest
            { Channel = NotificationChannelType.Sms, TemplateKey = "otp", Recipient = "+3725551234", Data = new JsonObject { ["code"] = "1" }, ReplyTo = "a@b.co" }));
    }

    [Fact]
    public async Task Attachments_travel_with_the_queued_email_and_are_checked_before_it_is_queued()
    {
        await using var env = new Env();
        await env.Seed();
        using var _ = env.Tenants.Use("acme");
        var request = Env.Welcome();
        var pdf = new NotificationAttachment("Arve 2026-0042.pdf", "application/pdf", "%PDF-1.7 test"u8.ToArray());
        var xml = new NotificationAttachment("Arve 2026-0042.xml", "application/xml", "<Invoice/>"u8.ToArray());
        await env.Notifications.SendAsync(new NotificationRequest
        {
            Channel = request.Channel, TemplateKey = request.TemplateKey, Recipient = request.Recipient, Data = request.Data, Attachments = [pdf, xml],
        });
        await env.Drain();
        var msg = Assert.Single(env.Email.Sent);
        Assert.Equal(["Arve 2026-0042.pdf", "Arve 2026-0042.xml"], msg.Attachments!.Select(a => a.FileName));
        Assert.Equal(pdf.Content, msg.Attachments![0].Content); // through the outbox and back, byte for byte

        var files = new List<(string, string, long)>();
        var smtp = new SmtpEmailChannel(new SmtpOptions { Host = "smtp.test", FromAddress = "no-reply@mail.test" }, new AttachmentsSmtp(files));
        await smtp.SendAsync(msg, default);
        Assert.Equal([("Arve 2026-0042.pdf", "application/pdf", pdf.Content.Length), ("Arve 2026-0042.xml", "application/xml", xml.Content.Length)], files);

        NotificationRequest With(params NotificationAttachment[] files) => new()
        {
            Channel = request.Channel, TemplateKey = request.TemplateKey, Recipient = request.Recipient, Data = request.Data, Attachments = files,
        };
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(With(pdf with { FileName = "../../etc/passwd" })));
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(With(pdf with { FileName = "a\r\nb.pdf" })));
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(With(pdf with { ContentType = "application/pdf\r\nX: y" })));
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(With(pdf with { Content = [] })));
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(With([.. Enumerable.Repeat(pdf, NotificationAttachment.MaxCount + 1)])));
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(With(pdf with { Content = new byte[NotificationAttachment.MaxTotalBytes + 1] })));
        await Assert.ThrowsAsync<InvalidAttachmentException>(() => env.Notifications.SendAsync(new NotificationRequest
            { Channel = NotificationChannelType.Sms, TemplateKey = "otp", Recipient = "+3725551234", Data = new JsonObject { ["code"] = "1" }, Attachments = [pdf] }));
    }

    /// <summary>Notes each attachment while the message is open (the channel disposes it, streams included, once sent).</summary>
    private sealed class AttachmentsSmtp(List<(string Name, string MediaType, long Length)> files) : ISmtpTransport
    {
        public Task SendAsync(MailMessage message, CancellationToken ct)
        {
            files.AddRange(message.Attachments.Select(a => (a.Name!, a.ContentType.MediaType, a.ContentStream.Length)));
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingSmtp : ISmtpTransport
    {
        private readonly List<MailMessage> _sent = [];
        public CapturingSmtp(out List<MailMessage> sent) => sent = _sent;
        public Task SendAsync(MailMessage message, CancellationToken ct) { _sent.Add(message); return Task.CompletedTask; }
    }
}
