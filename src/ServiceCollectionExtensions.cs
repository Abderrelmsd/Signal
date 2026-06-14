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
    public static IServiceCollection AddSignal(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ITemplateRenderer, SimpleTemplateRenderer>();
        // Singletons: Relay's processor (a singleton) resolves the destination, and none of these hold per-request state — tenancy is read from the ambient context per call.
        services.TryAddSingleton<ITemplateStore, TemplateStore>();
        services.TryAddSingleton<NotificationService>();
        services.TryAddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationService>());
        services.TryAddSingleton<INotificationStatus>(sp => sp.GetRequiredService<NotificationService>());
        services.AddSingleton<IRelayDestination, SignalDestination>();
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
