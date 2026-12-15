using JobScheduler.JobOrchestrator.Api.Workers;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class StuckRunLoopTests
{
    private readonly IRunService _runs = Substitute.For<IRunService>();
    private readonly FakeTimeProvider _time = new();
    private readonly FakeLogger<StuckRunLoop> _logger = new();

    private StuckRunLoop Loop() =>
        new(_runs, Options.Create(new StuckRunOptions { Limit = 7 }), _time, _logger);

    private int Scans() => WorkerTestSupport.Calls(_runs, nameof(IRunService.TimeOutOverdueAsync));

    [Fact]
    public async Task Scans_with_the_configured_limit_and_waits_the_interval_between_scans()
    {
        _runs.TimeOutOverdueAsync(Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns(new TimeOutSummary(0, 0, 0));
        var loop = Loop();

        await loop.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WorkerTestSupport.UntilAsync(() => Scans() == 1, "the first scan");
            await WorkerTestSupport.SettleAsync();
            Assert.Equal(1, Scans());
            await _runs.Received(1).TimeOutOverdueAsync(7, Arg.Any<CancellationToken>());

            _time.Advance(new StuckRunOptions().Interval);

            await WorkerTestSupport.UntilAsync(() => Scans() == 2, "the second scan");
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task A_failing_scan_is_logged_and_the_loop_goes_on()
    {
        _runs.TimeOutOverdueAsync(Arg.Any<int>(), Arg.Any<CancellationToken>())
            .Returns(_ => throw new InvalidOperationException("sql down"), _ => Task.FromResult(new TimeOutSummary(0, 0, 0)));
        var loop = Loop();

        await loop.StartAsync(TestContext.Current.CancellationToken);
        try
        {
            await WorkerTestSupport.UntilAsync(() => WorkerTestSupport.Logged(_logger, 4203), "the failure to be logged");

            _time.Advance(new StuckRunOptions().Interval);

            await WorkerTestSupport.UntilAsync(() => Scans() == 2, "the next scan");
        }
        finally
        {
            await loop.StopAsync(CancellationToken.None);
        }
    }
}
