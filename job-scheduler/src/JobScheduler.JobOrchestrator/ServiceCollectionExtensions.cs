using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.JobOrchestrator;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddJobOrchestrator(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<OrchestratorOptions>()
            .Bind(configuration.GetSection(OrchestratorOptions.SectionName))
            .Validate(
                o => o.ClaimBatchSize is >= 1 and <= OrchestratorOptions.MaxClaimBatchSize,
                $"{OrchestratorOptions.SectionName}:ClaimBatchSize must be between 1 and {OrchestratorOptions.MaxClaimBatchSize}.")
            .Validate(o => o.RunLease > TimeSpan.Zero, $"{OrchestratorOptions.SectionName}:RunLease must be greater than zero.")
            .Validate(
                o => o.LookAhead >= TimeSpan.Zero && o.LookAhead <= OrchestratorOptions.MaxLookAhead,
                $"{OrchestratorOptions.SectionName}:LookAhead must be between zero and {OrchestratorOptions.MaxLookAhead}.")
            .Validate(o => o.ClaimInterval > TimeSpan.Zero, $"{OrchestratorOptions.SectionName}:ClaimInterval must be greater than zero.");

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<ISnapshotService, SnapshotService>();
        services.TryAddSingleton<ISchedulerService, SchedulerService>();
        services.TryAddSingleton<IRunService, RunService>();
        return services;
    }
}
