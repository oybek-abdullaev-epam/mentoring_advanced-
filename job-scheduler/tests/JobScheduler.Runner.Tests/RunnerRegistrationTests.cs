using Azure.Monitor.OpenTelemetry.Exporter;
using JobScheduler.Messaging;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using NSubstitute;
using OpenTelemetry.Metrics;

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

    [Theory]
    [InlineData("00:00:00")]
    [InlineData("-00:00:01")]
    public void LongRunningThreshold_not_positive_fails(string value)
    {
        Assert.Throws<InvalidOperationException>(() => RunnerOptions.Bind(Config(("Runner:LongRunningThreshold", value))));
    }

    [Fact]
    public async Task Telemetry_is_off_without_a_connection_string()
    {
        var services = new ServiceCollection();
        services.AddRunnerTelemetry(Config());
        await using var provider = services.BuildServiceProvider();

        Assert.Null(provider.GetService<MeterProvider>());
    }

    [Fact]
    public async Task Telemetry_exports_with_the_shared_credential_when_a_connection_string_is_set()
    {
        const string connectionString = "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=https://localhost/";
        var credential = Substitute.For<Azure.Core.TokenCredential>();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(credential);
        services.AddRunner(Config(Enabled));
        services.AddRunnerTelemetry(Config((ServiceCollectionExtensions.AppInsightsConnectionStringKey, connectionString)));
        await using var provider = services.BuildServiceProvider();

        // Building the MeterProvider would start the exporter; checking the registration and options is enough.
        Assert.Contains(services, d => d.ServiceType == typeof(MeterProvider));
        var options = provider.GetRequiredService<IOptionsMonitor<AzureMonitorExporterOptions>>().CurrentValue;
        Assert.Equal(connectionString, options.ConnectionString);
        Assert.Same(credential, options.Credential);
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
