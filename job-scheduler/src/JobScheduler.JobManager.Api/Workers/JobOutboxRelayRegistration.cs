using JobScheduler.Messaging;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.JobManager.Api.Workers;

internal static class JobOutboxRelayRegistration
{
    public static IServiceCollection AddJobOutboxRelay(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        const string section = JobOutboxRelayOptions.SectionName;
        services.AddOptions<JobOutboxRelayOptions>()
            .Bind(configuration.GetSection(section))
            .Validate(o => o.Interval > TimeSpan.Zero, $"{section}:Interval must be greater than zero.")
            .Validate(
                o => o.BatchSize is >= 1 and <= JobOutboxRelayOptions.MaxBatchSize,
                $"{section}:BatchSize must be between 1 and {JobOutboxRelayOptions.MaxBatchSize}.");

        services.TryAddSingleton(TimeProvider.System);

        if (configuration.IsMessagingEnabled())
        {
            services.AddHostedService<JobOutboxRelay>();
        }

        return services;
    }
}
