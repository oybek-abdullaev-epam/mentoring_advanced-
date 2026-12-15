using JobScheduler.Messaging;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.Runner;

public static class ServiceCollectionExtensions
{
    public const string TargetHttpClientName = "runner-target";

    public static IServiceCollection AddRunner(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        if (!configuration.IsMessagingEnabled())
        {
            throw new InvalidOperationException(
                "The Runner only works with Service Bus. Set Messaging:Enabled=true and Messaging:FullyQualifiedNamespace.");
        }

        var runnerOptions = RunnerOptions.Bind(configuration);

        services.AddJobSchedulerMessaging(configuration);
        services.TryAddSingleton(TimeProvider.System);

        // The deadline is enforced per call by the handler; the default 100 s client timeout would cut it short.
        services.AddHttpClient(TargetHttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

        services.TryAddSingleton<RunStatusPublisher>();
        services.AddServiceBusConsumer<ExecuteJobHandler>(
            o => ConsumerSource.Queue(o.Entities.JobExecution),
            runnerOptions.MaxConcurrentCalls);
        return services;
    }
}
