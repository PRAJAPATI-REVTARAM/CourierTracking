using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Application.Features.Notifications;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Billing;
using CourierTracking.Infrastructure.Notifications;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure;

public static class BillingNotificationsRegistration
{
    /// <summary>
    /// Phase 7: pricing, invoices, payments and COD reconciliation; the notification outbox, its dispatcher and delay job,
    /// email/SMS providers (section "Notifications") and the real delivery-code sender. Hosts register this after
    /// <c>AddDeliveryOperations</c>. Provider settings are checked at start-up, and log-only providers are refused outside Development.
    /// </summary>
    public static IServiceCollection AddBillingAndNotifications(this IServiceCollection services, IConfiguration config)
    {
        services.TryAddScoped<PricingService>();
        services.TryAddScoped<InvoiceService>();
        services.TryAddScoped<BillingQueries>();
        services.TryAddScoped<CodService>();
        services.TryAddScoped<BillingAdminService>();

        services.AddOptions<NotificationOptions>().Bind(config.GetSection(NotificationOptions.SectionName)).ValidateDataAnnotations()
            .Validate(o => NotificationOptions.IsValidTrackingUrlTemplate(o.TrackingUrlTemplate),
                "Notifications:TrackingUrlTemplate must be an absolute https URL containing {trackingNumber}.")
            .ValidateOnStart();
        services.AddOptions<EmailProviderOptions>().Bind(config.GetSection(EmailProviderOptions.SectionName)).ValidateDataAnnotations()
            .Validate<IHostEnvironment>((o, env) => o.Provider != EmailProviderKind.Log || env.IsDevelopment(),
                "Notifications:Email:Provider 'Log' is for Development only. Configure Smtp or None.")
            .Validate(o => o.Provider != EmailProviderKind.Smtp || (!string.IsNullOrWhiteSpace(o.Host) && NotificationOptOut.Normalize(NotificationChannel.Email, o.FromAddress) is not null),
                "Notifications:Email needs Host and a valid FromAddress for SMTP.")
            .Validate(o => o.Security is "StartTls" or "SslOnConnect" or "None", "Notifications:Email:Security must be StartTls, SslOnConnect or None.")
            .ValidateOnStart();
        services.AddOptions<SmsProviderOptions>().Bind(config.GetSection(SmsProviderOptions.SectionName)).ValidateDataAnnotations()
            .Validate<IHostEnvironment>((o, env) => o.Provider != SmsProviderKind.Log || env.IsDevelopment(),
                "Notifications:Sms:Provider 'Log' is for Development only. Configure Twilio or None.")
            .Validate(o => o.Provider != SmsProviderKind.Twilio || (!string.IsNullOrWhiteSpace(o.AccountSid) && !string.IsNullOrWhiteSpace(o.AuthToken) &&
                                                                    (!string.IsNullOrWhiteSpace(o.MessagingServiceSid) || NotificationOptOut.Normalize(NotificationChannel.Sms, o.From) is not null)),
                "Notifications:Sms needs AccountSid, AuthToken and From (E.164) or MessagingServiceSid for Twilio. Keep the token in secrets, not appsettings.")
            .ValidateOnStart();

        // One provider per channel, chosen from configuration.
        var email = config.GetSection(EmailProviderOptions.SectionName).Get<EmailProviderOptions>() ?? new();
        if (email.Provider == EmailProviderKind.Smtp) services.AddSingleton<INotificationProvider, SmtpEmailProvider>();
        else if (email.Provider == EmailProviderKind.Log)
            services.AddSingleton<INotificationProvider>(sp => new LogNotificationProvider(NotificationChannel.Email, sp.GetRequiredService<ILogger<LogNotificationProvider>>()));
        var sms = config.GetSection(SmsProviderOptions.SectionName).Get<SmsProviderOptions>() ?? new();
        if (sms.Provider == SmsProviderKind.Twilio)
        {
            services.AddHttpClient(TwilioSmsProvider.HttpClientName, c =>
            {
                c.BaseAddress = new Uri("https://api.twilio.com/");
                c.Timeout = TimeSpan.FromSeconds(Math.Clamp(sms.TimeoutSeconds, 5, 120));
            });
            services.AddSingleton<INotificationProvider, TwilioSmsProvider>();
        }
        else if (sms.Provider == SmsProviderKind.Log)
            services.AddSingleton<INotificationProvider>(sp => new LogNotificationProvider(NotificationChannel.Sms, sp.GetRequiredService<ILogger<LogNotificationProvider>>()));

        services.AddMemoryCache();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<INotificationProviderRegistry, NotificationProviderRegistry>();
        services.TryAddSingleton<NotificationTemplateCache>();
        services.TryAddSingleton<NotificationQueue>();
        // Picked up by AddCourierDatabase: the DbContext options add it when it is registered.
        services.TryAddSingleton<NotificationOutboxInterceptor>();
        services.TryAddScoped<NotificationAdminService>();
        services.Replace(ServiceDescriptor.Singleton<IDeliveryOtpSender, NotificationOtpSender>());
        services.AddHostedService<NotificationDispatcher>();
        services.AddHostedService<DelayedShipmentNotifier>();
        return services;
    }
}
