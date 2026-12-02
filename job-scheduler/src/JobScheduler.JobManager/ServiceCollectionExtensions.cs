using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.JobManager;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddJobManager(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddSingleton<IJobService, JobService>();
        return services;
    }
}
