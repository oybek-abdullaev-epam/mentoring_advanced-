using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JobScheduler.Messaging;

public static class ServiceCollectionExtensions
{
    public static bool IsMessagingEnabled(this IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return bool.TryParse(configuration[$"{MessagingOptions.SectionName}:Enabled"], out var enabled) && enabled;
    }

    public static IServiceCollection AddJobSchedulerMessaging(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        const string section = MessagingOptions.SectionName;
        services.AddOptions<MessagingOptions>()
            .Bind(configuration.GetSection(section))
            .Validate(
                o => !o.Enabled || !string.IsNullOrWhiteSpace(o.FullyQualifiedNamespace),
                $"{section}:FullyQualifiedNamespace is required when {section}:Enabled is true.")
            .Validate(
                o => o.MaxConcurrentCalls is >= 1 and <= MessagingOptions.MaxAllowedConcurrentCalls,
                $"{section}:MaxConcurrentCalls must be between 1 and {MessagingOptions.MaxAllowedConcurrentCalls}.")
            .Validate(
                o => o.Entities is { } e && AllSet(e.JobEvents, e.JobEventsSubscription, e.JobExecution, e.JobStatus, e.JobRunEvents),
                $"{section}:Entities names must not be empty.");

        if (!configuration.IsMessagingEnabled())
        {
            return services;
        }

        services.TryAddSingleton<TokenCredential>(_ =>
            new DefaultAzureCredential(new DefaultAzureCredentialOptions { ExcludeInteractiveBrowserCredential = true }));
        services.TryAddSingleton(sp =>
            new ServiceBusClient(
                sp.GetRequiredService<IOptions<MessagingOptions>>().Value.FullyQualifiedNamespace,
                sp.GetRequiredService<TokenCredential>()));
        services.TryAddSingleton<IMessagePublisher, ServiceBusMessagePublisher>();
        return services;
    }

    public static IServiceCollection AddServiceBusConsumer<THandler>(
        this IServiceCollection services,
        Func<MessagingOptions, ConsumerSource> source,
        int? maxConcurrentCalls = null)
        where THandler : class, IMessageHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(source);

        services.TryAddSingleton<THandler>();
        services.AddSingleton<IHostedService>(sp =>
        {
            var options = sp.GetRequiredService<IOptions<MessagingOptions>>().Value;
            return new ServiceBusConsumer<THandler>(
                sp.GetRequiredService<ServiceBusClient>(),
                sp.GetRequiredService<THandler>(),
                source(options),
                maxConcurrentCalls ?? options.MaxConcurrentCalls,
                sp.GetRequiredService<ILogger<ServiceBusConsumer<THandler>>>());
        });
        return services;
    }

    private static bool AllSet(params string?[] names) => names.All(n => !string.IsNullOrWhiteSpace(n));
}
