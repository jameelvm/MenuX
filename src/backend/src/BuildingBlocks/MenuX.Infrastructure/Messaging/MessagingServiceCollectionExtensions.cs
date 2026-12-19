using Amazon.SQS;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace MenuX.Infrastructure.Messaging;

public static class MessagingServiceCollectionExtensions
{
    /// <summary>Registers the transactional outbox for the given module schemas (each needs a <c>&lt;schema&gt;.outbox</c> table).</summary>
    public static IServiceCollection AddMenuXOutbox(this IServiceCollection services, params string[] schemas)
    {
        ArgumentNullException.ThrowIfNull(schemas);
        var registered = GetOrAddSingleton<OutboxSchemas>(services);
        foreach (var schema in schemas)
        {
            registered.Add(schema);
        }

        services.AddScoped<IOutbox, PostgresOutbox>();
        return services;
    }

    /// <summary>Registers a message handler (scoped) for a queue and message type.</summary>
    public static IServiceCollection AddMessageHandler<THandler>(
        this IServiceCollection services, string queue, string messageType,
        TenantRequirement tenantRequirement = TenantRequirement.ActiveTenant, string? inboxSchema = null)
        where THandler : class, IMessageHandler
    {
        GetOrAddSingleton<MessageHandlerRegistry>(services)
            .Add(new MessageHandlerRegistration(queue, messageType, typeof(THandler), tenantRequirement, inboxSchema));
        services.AddScoped<THandler>();
        return services;
    }

    /// <summary>
    /// SQS client, queue directory, outbox relay and message processor (worker host). With
    /// <paramref name="runBackgroundServices"/> the relay and the consumers run as hosted services, after
    /// the local queues have been provisioned (emulator only).
    /// </summary>
    public static IServiceCollection AddMenuXSqs(this IServiceCollection services, IConfiguration configuration, bool runBackgroundServices = true)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        services.Configure<SqsOptions>(configuration.GetSection(SqsOptions.Section));
        services.AddSingleton(sp => SqsClientFactory.Create(sp.GetRequiredService<IOptions<SqsOptions>>().Value));
        services.AddSingleton<SqsQueueDirectory>();
        services.AddSingleton<IDelayedMessageSender, SqsDelayedMessageSender>();
        services.AddSingleton<OutboxRelay>();
        services.AddSingleton<SqsMessageProcessor>();
        GetOrAddSingleton<OutboxSchemas>(services);
        GetOrAddSingleton<MessageHandlerRegistry>(services);

        if (runBackgroundServices)
        {
            services.AddHostedService<SqsQueueProvisioningService>();
            services.AddHostedService<OutboxRelayService>();
            services.AddHostedService<SqsConsumerService>();
        }

        return services;
    }

    private static T GetOrAddSingleton<T>(IServiceCollection services)
        where T : class, new()
    {
        ArgumentNullException.ThrowIfNull(services);
        if (services.FirstOrDefault(d => d.ServiceType == typeof(T) && d.ImplementationInstance is T)?.ImplementationInstance is T existing)
        {
            return existing;
        }

        var instance = new T();
        services.AddSingleton(instance);
        return instance;
    }
}

/// <summary>Creates the local queues and DLQs before the relay and consumers start (emulator only).</summary>
internal sealed class SqsQueueProvisioningService(IAmazonSQS sqs, IOptions<SqsOptions> options) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken) =>
        options.Value.ProvisionQueues ? SqsQueueProvisioner.EnsureQueuesAsync(sqs, options.Value, cancellationToken) : Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
