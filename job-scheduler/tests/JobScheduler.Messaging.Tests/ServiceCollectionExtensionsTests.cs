using Azure.Core;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;

namespace JobScheduler.Messaging.Tests;

public class ServiceCollectionExtensionsTests
{
    private static IConfiguration Config(bool enabled) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Messaging:Enabled"] = enabled ? "true" : "false",
            ["Messaging:FullyQualifiedNamespace"] = enabled ? "sb-x.servicebus.windows.net" : null,
        })
        .Build();

    private static ServiceProvider Build(bool enabled, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<TokenCredential>());
        services.AddJobSchedulerMessaging(Config(enabled));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class NoopHandler : IMessageHandler
    {
        public Task<MessageDisposition> HandleAsync(IncomingMessage message, CancellationToken ct) =>
            Task.FromResult(MessageDisposition.Complete);
    }

    [Fact]
    public async Task Disabled_registers_no_client_and_no_publisher()
    {
        await using var provider = Build(enabled: false);

        Assert.Null(provider.GetService<ServiceBusClient>());
        Assert.Null(provider.GetService<IMessagePublisher>());
    }

    [Fact]
    public async Task Enabled_registers_client_and_publisher()
    {
        await using var provider = Build(enabled: true);

        Assert.NotNull(provider.GetService<ServiceBusClient>());
        Assert.IsType<ServiceBusMessagePublisher>(provider.GetService<IMessagePublisher>());
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("false", false)]
    [InlineData("nonsense", false)]
    [InlineData(null, false)]
    public void IsMessagingEnabled_reads_the_flag(string? value, bool expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Messaging:Enabled"] = value })
            .Build();

        Assert.Equal(expected, config.IsMessagingEnabled());
    }

    [Fact]
    public async Task AddServiceBusConsumer_registers_a_hosted_consumer_with_the_handler()
    {
        await using var provider = Build(
            enabled: true,
            s => s.AddServiceBusConsumer<NoopHandler>(o => ConsumerSource.Queue(o.Entities.JobStatus), maxConcurrentCalls: 2));

        var hosted = Assert.Single(provider.GetServices<IHostedService>());
        Assert.IsType<ServiceBusConsumer<NoopHandler>>(hosted);
        Assert.NotNull(provider.GetService<NoopHandler>());
    }
}
