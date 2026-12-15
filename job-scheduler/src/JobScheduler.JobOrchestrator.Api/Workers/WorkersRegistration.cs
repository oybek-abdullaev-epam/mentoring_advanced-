using JobScheduler.Messaging;

namespace JobScheduler.JobOrchestrator.Api.Workers;

internal static class WorkersRegistration
{
    public static IServiceCollection AddOrchestratorWorkers(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<RelayOptions>()
            .Bind(configuration.GetSection(RelayOptions.SectionName))
            .Validate(o => o.Interval > TimeSpan.Zero, $"{RelayOptions.SectionName}:Interval must be greater than zero.")
            .Validate(
                o => o.BatchSize is >= 1 and <= RelayOptions.MaxBatchSize,
                $"{RelayOptions.SectionName}:BatchSize must be between 1 and {RelayOptions.MaxBatchSize}.");

        services.AddOptions<StuckRunOptions>()
            .Bind(configuration.GetSection(StuckRunOptions.SectionName))
            .Validate(o => o.Interval > TimeSpan.Zero, $"{StuckRunOptions.SectionName}:Interval must be greater than zero.")
            .Validate(
                o => o.Limit is >= 1 and <= StuckRunOptions.MaxLimit,
                $"{StuckRunOptions.SectionName}:Limit must be between 1 and {StuckRunOptions.MaxLimit}.");

        if (!configuration.IsMessagingEnabled())
        {
            return services;
        }

        services.AddServiceBusConsumer<SnapshotEventsHandler>(
            o => ConsumerSource.TopicSubscription(o.Entities.JobEvents, o.Entities.JobEventsSubscription));
        services.AddServiceBusConsumer<RunStatusHandler>(o => ConsumerSource.Queue(o.Entities.JobStatus));

        services.AddHostedService<ClaimLoop>();
        services.AddHostedService<RunOutboxRelay>();
        services.AddHostedService<StuckRunLoop>();
        return services;
    }
}
