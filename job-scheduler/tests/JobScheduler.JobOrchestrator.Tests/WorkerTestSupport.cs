using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using Microsoft.Extensions.Logging.Testing;

namespace JobScheduler.JobOrchestrator.Tests;

internal static class WorkerTestSupport
{
    // Workers run on the thread pool, so a test polls instead of assuming how far they have got.
    public static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for: {what}.");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    // For "nothing more happens": gives a worker that would run on a little time to do so.
    public static Task SettleAsync() => Task.Delay(100, TestContext.Current.CancellationToken);

    public static int Calls(object substitute, string method) => substitute.ReceivedArgs(method).Count();

    public static IReadOnlyList<ClaimedRun> Claimed(int count, JobRunStatus status = JobRunStatus.Pending) =>
        [.. Enumerable.Range(0, count).Select(_ => new ClaimedRun
        {
            RunId = Guid.NewGuid(),
            JobId = Guid.NewGuid(),
            ScheduledFor = Runs.ScheduledFor,
            Status = status,
        })];

    public static bool Logged(FakeLogger logger, int eventId) => logger.Collector.GetSnapshot().Any(r => r.Id.Id == eventId);
}
