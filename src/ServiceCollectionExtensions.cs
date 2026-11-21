using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Bedrock;
using Relay;
using Signal.Channels;
using Signal.Data;

namespace Signal;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers Signal: <see cref="INotificationService"/>, <see cref="INotificationStatus"/>, <see cref="ITemplateStore"/>, the renderer and the Relay destination.
    /// Requires Relay (<c>AddRelay</c> + dispatcher) and Bedrock. Add channels with <c>AddSignalSmtp/Twilio/Fcm/InApp</c> and storage with <c>AddSignalBedrockData</c>.
    /// </summary>
    public static IServiceCollection AddSignal(this IServiceCollection services, Action<SignalOptions>? configure = null)
    {
        var options = services.AddOptions<SignalOptions>();
        if (configure is not null) options.Configure(configure);
        services.TryAddSingleton<ISignalUnits>(sp => new FactoryUnits(sp.GetRequiredService<ISignalDbFactory>()));
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITemplateRenderer, SimpleTemplateRenderer>();
        // Singletons: Relay's processor (a singleton) resolves the destination, and none of these hold per-request state — tenancy is read from the ambient context per call.
        services.TryAddSingleton<ITemplateStore, TemplateStore>();
        services.TryAddSingleton<NotificationService>();
        services.TryAddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationService>());
        services.TryAddSingleton<INotificationStatus>(sp => sp.GetRequiredService<NotificationService>());
        services.TryAddSingleton<ISystemNotificationService, SystemNotificationService>();
        services.AddSingleton<IRelayDestination, SignalDestination>();
        return services;
    }

    /// <summary>A template the product ships: used for a key, channel and locale when the tenant has none of its own.</summary>
    public static IServiceCollection AddSignalTemplate(this IServiceCollection services, NotificationTemplate template) =>
        services.AddSingleton(new ProductTemplate(template));

    /// <summary>
    /// Signal's tables through Bedrock sessions: each tenant's notifications, templates and inbox on the tenant's own cluster, in a
    /// transaction. Call before <see cref="AddSignal"/>.
    /// </summary>
    public static IServiceCollection AddSignalBedrockSessions(this IServiceCollection services)
    {
        services.AddBedrockSessions<SignalDb>(_ => { });
        services.AddBedrockDbContext<SignalDb>(); // the system context, for provider callbacks without a tenant
        services.RemoveAll<ISignalUnits>();
        services.AddSingleton<ISignalUnits, SessionUnits>();
        return services;
    }

    public static IServiceCollection AddSignalBedrockData(this IServiceCollection services)
    {
        services.AddBedrockDbContext<SignalDb>();
        services.TryAddSingleton<ISignalDbFactory, BedrockSignalDbFactory>();
        return services;
    }

    /// <summary>Email via SMTP (SES-compatible).</summary>
    public static IServiceCollection AddSignalSmtp(this IServiceCollection services, Action<SmtpOptions> configure, ISmtpTransport? transport = null)
    {
        var o = new SmtpOptions();
        configure(o);
        return services.AddSingleton<INotificationChannel>(new SmtpEmailChannel(o, transport));
    }

    /// <summary>SMS via Twilio.</summary>
    public static IServiceCollection AddSignalTwilio(this IServiceCollection services, Action<TwilioOptions> configure, HttpMessageHandler? handler = null)
    {
        var o = new TwilioOptions();
        configure(o);
        return services.AddSingleton<INotificationChannel>(new TwilioSmsChannel(handler is null ? new HttpClient() : new HttpClient(handler), o));
    }

    /// <summary>Push via Firebase Cloud Messaging.</summary>
    public static IServiceCollection AddSignalFcm(this IServiceCollection services, Action<FcmOptions> configure, HttpMessageHandler? handler = null)
    {
        var o = new FcmOptions();
        configure(o);
        return services.AddSingleton<INotificationChannel>(sp => new FcmPushChannel(handler is null ? new HttpClient() : new HttpClient(handler), o, sp.GetService<TimeProvider>()));
    }

    /// <summary>In-app inbox (stored in Signal's database). Optionally register an <see cref="IInboxNotifier"/> to push realtime updates (e.g. via Pulse).</summary>
    public static IServiceCollection AddSignalInApp(this IServiceCollection services)
    {
        services.AddSingleton<InAppChannel>();
        services.AddSingleton<INotificationChannel>(sp => sp.GetRequiredService<InAppChannel>());
        services.AddSingleton<IInbox>(sp => sp.GetRequiredService<InAppChannel>());
        return services;
    }
}
