using Azure.Core;
using Azure.Monitor.OpenTelemetry.Exporter;
using JobScheduler.Messaging;
using Microsoft.Extensions.DependencyInjection.Extensions;
using OpenTelemetry.Metrics;

namespace JobScheduler.Runner;

public static class ServiceCollectionExtensions
{
    public const string TargetHttpClientName = "runner-target";

    public const string AppInsightsConnectionStringKey = "APPLICATIONINSIGHTS_CONNECTION_STRING";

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
        services.AddMetrics();
        services.TryAddSingleton(runnerOptions);
        services.TryAddSingleton<RunnerMetrics>();

        // The deadline is enforced per call by the handler; the default 100 s client timeout would cut it short.
        services.AddHttpClient(TargetHttpClientName, c => c.Timeout = Timeout.InfiniteTimeSpan);

        services.TryAddSingleton<RunStatusPublisher>();
        services.AddServiceBusConsumer<ExecuteJobHandler>(
            o => ConsumerSource.Queue(o.Entities.JobExecution),
            runnerOptions.MaxConcurrentCalls);
        return services;
    }

    public static IServiceCollection AddRunnerTelemetry(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var connectionString = configuration[AppInsightsConnectionStringKey];
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            return services;
        }

        // Metrics only: logs already reach Log Analytics through the Container Apps console.
        services.AddOpenTelemetry().WithMetrics(metrics => metrics
            .AddMeter(RunnerMetrics.MeterName)
            .AddAzureMonitorMetricExporter());

        services.AddOptions<AzureMonitorExporterOptions>()
            .Configure<TokenCredential>((options, credential) =>
            {
                options.ConnectionString = connectionString;
                options.Credential = credential;
                options.EnableLiveMetrics = false;
            });
        return services;
    }
}
