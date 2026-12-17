using Microsoft.Extensions.Configuration;

namespace JobScheduler.Runner;

public sealed class RunnerOptions
{
    public const string SectionName = "Runner";

    public const int MaxAllowedConcurrentCalls = 64;

    public int MaxConcurrentCalls { get; set; } = 16;

    public TimeSpan LongRunningThreshold { get; set; } = TimeSpan.FromSeconds(30);

    // The consumer takes its concurrency at registration time, so the value is read and checked here, at startup.
    public static RunnerOptions Bind(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        var options = new RunnerOptions();
        configuration.GetSection(SectionName).Bind(options);
        if (options.MaxConcurrentCalls is < 1 or > MaxAllowedConcurrentCalls)
        {
            throw new InvalidOperationException(
                $"{SectionName}:MaxConcurrentCalls must be between 1 and {MaxAllowedConcurrentCalls}.");
        }

        if (options.LongRunningThreshold <= TimeSpan.Zero)
        {
            throw new InvalidOperationException($"{SectionName}:LongRunningThreshold must be greater than zero.");
        }

        return options;
    }
}
