namespace JobScheduler.Messaging.Tests;

public class ServiceBusMessageFactoryTests
{
    [Fact]
    public void Create_sets_every_common_property()
    {
        var outgoing = TestData.Outgoing();

        var message = ServiceBusMessageFactory.Create(outgoing);

        Assert.Equal("run-1:started", message.MessageId);
        Assert.Equal("RunStarted", message.Subject);
        Assert.Equal("application/json", message.ContentType);
        Assert.Equal("run-1", message.CorrelationId);
        Assert.Equal("runner", message.ApplicationProperties["source"]);
        Assert.Equal(1, message.ApplicationProperties["schemaVersion"]);
        Assert.Equal(TestData.JobId.ToString(), message.ApplicationProperties["jobId"]);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes(outgoing.Body), message.Body.ToArray());
    }

    [Fact]
    public void Create_stamps_unspecified_occurredAt_as_utc()
    {
        var message = ServiceBusMessageFactory.Create(TestData.Outgoing());

        var occurredAt = Assert.IsType<DateTime>(message.ApplicationProperties["occurredAt"]);
        Assert.Equal(DateTimeKind.Utc, occurredAt.Kind);
        Assert.Equal(new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc), occurredAt);
    }

    [Fact]
    public void Create_converts_local_occurredAt_to_utc()
    {
        var local = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Local);

        var message = ServiceBusMessageFactory.Create(TestData.Outgoing() with { OccurredAt = local });

        var occurredAt = Assert.IsType<DateTime>(message.ApplicationProperties["occurredAt"]);
        Assert.Equal(local.ToUniversalTime(), occurredAt);
    }

    [Fact]
    public void OrchestratorSource_includes_the_shard()
    {
        Assert.Equal("job-orchestrator/shard-3", MessagingNames.OrchestratorSource(3));
    }
}
