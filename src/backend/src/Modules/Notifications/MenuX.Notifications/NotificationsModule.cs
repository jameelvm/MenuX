using MenuX.Notifications.Contracts;
using MenuX.Notifications.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace MenuX.Notifications;

/// <summary>Registers the Notifications module: email texts and sending (doc 05 §3).</summary>
public static class NotificationsModule
{
    public static IServiceCollection AddNotificationsModule(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services;
    }

    /// <summary>Worker only: the API never sends email itself, so a slow mail server can't block a page.</summary>
    public static IServiceCollection AddNotificationsWorker(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<EmailOptions>(configuration.GetSection(EmailOptions.Section));
        services.AddSingleton<IInvitationEmails, SmtpInvitationEmails>();
        return services;
    }
}
