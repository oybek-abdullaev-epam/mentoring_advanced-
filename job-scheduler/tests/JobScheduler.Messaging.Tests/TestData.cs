namespace JobScheduler.Messaging.Tests;

internal static class TestData
{
    public static readonly Guid JobId = Guid.Parse("11111111-2222-3333-4444-555555555555");

    public static OutgoingMessage Outgoing(string entity = "job-status", string body = """{"a":"ü"}""") => new(
        entity,
        MessagingNames.RunStarted,
        "run-1:started",
        "run-1",
        MessagingNames.RunnerSource,
        JobId,
        new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Unspecified),
        body);
}
