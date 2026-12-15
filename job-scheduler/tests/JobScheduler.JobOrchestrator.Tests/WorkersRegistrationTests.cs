using JobScheduler.JobOrchestrator.Api.Workers;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class WorkersRegistrationTests
{
    [Fact]
    public void Messaging_disabled_registers_no_workers_or_consumers_and_the_host_starts()
    {
        using var factory = new WebApplicationFactory<Program>();
        using var client = factory.CreateClient();

        var hosted = factory.Services.GetServices<IHostedService>().Select(s => s.GetType().Name).ToArray();

        Assert.DoesNotContain(hosted, n => n is nameof(ClaimLoop) or nameof(RunOutboxRelay) or nameof(StuckRunLoop));
        Assert.DoesNotContain(hosted, n => n.StartsWith("ServiceBusConsumer", StringComparison.Ordinal));
    }

    [Fact]
    public void Messaging_enabled_registers_the_three_loops_and_both_consumers()
    {
        var configuration = Config(("Messaging:Enabled", "true"));
        var services = new ServiceCollection();

        services.AddOrchestratorWorkers(configuration);

        var hosted = services.Where(d => d.ServiceType == typeof(IHostedService)).ToArray();
        Assert.Equal(5, hosted.Length);
    }

    [Theory]
    [InlineData("JobOrchestrator:Relay:Interval", "00:00:00")]
    [InlineData("JobOrchestrator:Relay:BatchSize", "0")]
    [InlineData("JobOrchestrator:Relay:BatchSize", "1001")]
    public void Relay_options_are_validated_when_first_read(string key, string value)
    {
        using var provider = Provider(Config((key, value)));

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<RelayOptions>>().Value);
    }

    [Theory]
    [InlineData("JobOrchestrator:StuckRuns:Interval", "00:00:00")]
    [InlineData("JobOrchestrator:StuckRuns:Limit", "0")]
    [InlineData("JobOrchestrator:StuckRuns:Limit", "1001")]
    public void Stuck_run_options_are_validated_when_first_read(string key, string value)
    {
        using var provider = Provider(Config((key, value)));

        Assert.Throws<OptionsValidationException>(() => provider.GetRequiredService<IOptions<StuckRunOptions>>().Value);
    }

    [Fact]
    public void Defaults_are_valid()
    {
        using var provider = Provider(Config());

        Assert.Equal(TimeSpan.FromSeconds(1), provider.GetRequiredService<IOptions<RelayOptions>>().Value.Interval);
        Assert.Equal(100, provider.GetRequiredService<IOptions<RelayOptions>>().Value.BatchSize);
        Assert.Equal(TimeSpan.FromSeconds(10), provider.GetRequiredService<IOptions<StuckRunOptions>>().Value.Interval);
        Assert.Equal(1000, provider.GetRequiredService<IOptions<StuckRunOptions>>().Value.Limit);
    }

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => (string?)v.Value))
            .Build();

    private static ServiceProvider Provider(IConfiguration configuration) =>
        new ServiceCollection().AddOrchestratorWorkers(configuration).BuildServiceProvider();
}
