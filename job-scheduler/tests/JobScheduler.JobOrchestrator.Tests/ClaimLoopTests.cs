using JobScheduler.Dal.Contracts;
using JobScheduler.JobOrchestrator.Api.Workers;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class ClaimLoopTests
{
    private readonly ISchedulerService _scheduler = Substitute.For<ISchedulerService>();
    private readonly FakeTimeProvider _time = new();
    private readonly FakeLogger<ClaimLoop> _logger = new();

    private ClaimLoop Loop(int batchSize = 2) => new(
        _scheduler,
        new FakeShardedFactory(),
        Options.Create(new OrchestratorOptions { ClaimBatchSize = batchSize }),
        _time,
        _logger);

    private int Claims(int shardId) =>
        _scheduler.ReceivedArgs(nameof(ISchedulerService.ClaimAsync)).Count(a => (int)a[0]! == shardId);

    [Fact]
    public async Task RunShardOnce_returns_the_claimed_count_and_logs_pending_and_lock_failed()
    {
        _scheduler.ClaimAsync(0, Arg.Any<CancellationToken>())
            .Returns([.. WorkerTestSupport.Claimed(2), .. WorkerTestSupport.Claimed(1, JobRunStatus.LockFailed)]);

        var count = await Loop().RunShardOnceAsync(0, TestContext.Current.CancellationToken);

        Assert.Equal(3, count);
        var record = Assert.Single(_logger.Collector.GetSnapshot(), r => r.Id.Id == 4201);
        Assert.Contains("shard=0 pending=2 lockFailed=1", record.Message);
    }

    [Fact]
    public async Task RunShardOnce_logs_nothing_when_nothing_was_claimed()
    {
        _scheduler.ClaimAsync(0, Arg.Any<CancellationToken>()).Returns(WorkerTestSupport.Claimed(0));

        await Loop().RunShardOnceAsync(0, TestContext.Current.CancellationToken);

        Assert.False(WorkerTestSupport.Logged(_logger, 4201));
    }

    [Fact]
    public async Task A_full_batch_is_followed_by_another_claim_at_once_and_a_short_one_waits_the_interval()
    {
        _scheduler.ClaimAsync(0, Arg.Any<CancellationToken>()).Returns(WorkerTestSupport.Claimed(2), WorkerTestSupport.Claimed(1));
        _scheduler.ClaimAsync(1, Arg.Any<CancellationToken>()).Returns(WorkerTestSupport.Claimed(0));
        var loop = Loop();

        await loop.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WorkerTestSupport.UntilAsync(() => Claims(0) == 2, "two claims on shard 0");
            await WorkerTestSupport.SettleAsync();
            Assert.Equal(2, Claims(0));
            Assert.Equal(1, Claims(1));

            _time.Advance(new OrchestratorOptions().ClaimInterval);

            await WorkerTestSupport.UntilAsync(() => Claims(0) == 3 && Claims(1) == 2, "a claim per shard after the interval");
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_failing_iteration_is_logged_and_the_loop_goes_on()
    {
        _scheduler.ClaimAsync(0, Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("sql down"), _ => Task.FromResult(WorkerTestSupport.Claimed(0)));
        _scheduler.ClaimAsync(1, Arg.Any<CancellationToken>()).Returns(WorkerTestSupport.Claimed(0));
        var loop = Loop();

        await loop.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WorkerTestSupport.UntilAsync(() => WorkerTestSupport.Logged(_logger, 4203), "the failure to be logged");

            _time.Advance(new OrchestratorOptions().ClaimInterval);

            await WorkerTestSupport.UntilAsync(() => Claims(0) == 2, "the next claim after the failure");
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }
}
