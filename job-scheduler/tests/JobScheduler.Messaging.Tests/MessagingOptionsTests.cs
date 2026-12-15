using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace JobScheduler.Messaging.Tests;

public class MessagingOptionsTests
{
    private static MessagingOptions Resolve(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddJobSchedulerMessaging(configuration);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<MessagingOptions>>().Value;
    }

    [Fact]
    public void Disabled_without_a_namespace_is_valid_and_has_defaults()
    {
        var options = Resolve([]);

        Assert.False(options.Enabled);
        Assert.Equal(8, options.MaxConcurrentCalls);
        Assert.Equal("job-events", options.Entities.JobEvents);
        Assert.Equal("orchestrator", options.Entities.JobEventsSubscription);
        Assert.Equal("job-execution", options.Entities.JobExecution);
        Assert.Equal("job-status", options.Entities.JobStatus);
        Assert.Equal("job-run-events", options.Entities.JobRunEvents);
    }

    [Fact]
    public void Enabled_without_a_namespace_fails()
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Resolve(new() { ["Messaging:Enabled"] = "true" }));

        Assert.Contains("FullyQualifiedNamespace", ex.Message);
    }

    [Fact]
    public void Enabled_with_a_namespace_binds_values()
    {
        var options = Resolve(new()
        {
            ["Messaging:Enabled"] = "true",
            ["Messaging:FullyQualifiedNamespace"] = "sb-x.servicebus.windows.net",
            ["Messaging:Entities:JobStatus"] = "custom-status",
        });

        Assert.Equal("sb-x.servicebus.windows.net", options.FullyQualifiedNamespace);
        Assert.Equal("custom-status", options.Entities.JobStatus);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65")]
    public void MaxConcurrentCalls_out_of_range_fails(string value)
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Resolve(new() { ["Messaging:MaxConcurrentCalls"] = value }));

        Assert.Contains("MaxConcurrentCalls", ex.Message);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("64")]
    public void MaxConcurrentCalls_bounds_are_valid(string value)
    {
        Assert.Equal(int.Parse(value), Resolve(new() { ["Messaging:MaxConcurrentCalls"] = value }).MaxConcurrentCalls);
    }

    [Fact]
    public void Empty_entity_name_fails()
    {
        Assert.Throws<OptionsValidationException>(() => Resolve(new() { ["Messaging:Entities:JobExecution"] = " " }));
    }
}
