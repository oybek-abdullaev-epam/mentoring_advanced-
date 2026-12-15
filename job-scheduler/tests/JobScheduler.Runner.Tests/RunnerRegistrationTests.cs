using JobScheduler.Messaging;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace JobScheduler.Runner.Tests;

public class RunnerRegistrationTests
{
    private static IConfiguration Config(params (string Key, string? Value)[] values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.ToDictionary(v => v.Key, v => v.Value))
        .Build();

    private static readonly (string, string?)[] Enabled =
    [
        ("Messaging:Enabled", "true"),
        ("Messaging:FullyQualifiedNamespace", "sb-x.servicebus.windows.net"),
    ];

    [Fact]
    public void Startup_fails_when_messaging_is_disabled()
    {
        var ex = Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddRunner(Config(("Messaging:Enabled", "false"))));

        Assert.Contains("Messaging:Enabled=true", ex.Message);
    }

    [Fact]
    public void Defaults_to_16_concurrent_calls()
    {
        Assert.Equal(16, RunnerOptions.Bind(Config()).MaxConcurrentCalls);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    public void MaxConcurrentCalls_out_of_range_fails(string value)
    {
        Assert.Throws<InvalidOperationException>(() => RunnerOptions.Bind(Config(("Runner:MaxConcurrentCalls", value))));
    }

    [Fact]
    public async Task Registers_the_consumer_and_no_dal()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<Azure.Core.TokenCredential>());
        services.AddRunner(Config(Enabled));
        await using var provider = services.BuildServiceProvider();

        Assert.Single(provider.GetServices<IHostedService>(), s => s is ServiceBusConsumer<ExecuteJobHandler>);
        Assert.NotNull(provider.GetService<IHttpClientFactory>());
        Assert.Null(provider.GetService<IJobRunRepository>());
    }
}
