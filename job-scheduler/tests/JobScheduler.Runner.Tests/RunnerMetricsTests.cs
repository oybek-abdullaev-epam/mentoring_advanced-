using System.Net;
using JobScheduler.Dal.Contracts;
using JobScheduler.Messaging;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;

namespace JobScheduler.Runner.Tests;

public sealed class RunnerMetricsTests : IDisposable
{
    private readonly RunnerHarness _h = new();
    private readonly MetricCollector<long> _processed;
    private readonly MetricCollector<long> _failed;
    private readonly MetricCollector<long> _longRunning;
    private readonly MetricCollector<double> _duration;

    public RunnerMetricsTests()
    {
        _processed = _h.Collect<long>("runner.tasks.processed");
        _failed = _h.Collect<long>("runner.tasks.failed");
        _longRunning = _h.Collect<long>("runner.tasks.long_running");
        _duration = _h.Collect<double>("runner.task.duration");
    }

    public void Dispose()
    {
        _processed.Dispose();
        _failed.Dispose();
        _longRunning.Dispose();
        _duration.Dispose();
    }

    private static long Sum(MetricCollector<long> collector) => collector.GetMeasurementSnapshot().Sum(m => m.Value);

    private static FakeHttpHandler TakesSeconds(RunnerHarness h, int seconds, HttpStatusCode code = HttpStatusCode.OK) =>
        new((_, _) =>
        {
            h.Time.Advance(TimeSpan.FromSeconds(seconds));
            return Task.FromResult(new HttpResponseMessage(code));
        });

    [Fact]
    public async Task Fast_success_counts_one_processed_task_and_records_the_logged_duration()
    {
        _h.Http = TakesSeconds(_h, 2);

        await _h.HandleAsync();

        Assert.Equal(1, Sum(_processed));
        Assert.Equal(0, Sum(_failed));
        Assert.Equal(0, Sum(_longRunning));
        var duration = Assert.Single(_duration.GetMeasurementSnapshot());
        var logged = _h.Logger.Collector.GetSnapshot().Single(r => r.Id.Id == 5003).GetStructuredStateValue("DurationMs");
        Assert.Equal(logged, ((long)duration.Value).ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.Empty(duration.Tags);
    }

    [Fact]
    public async Task Non_2xx_counts_a_failed_task()
    {
        _h.Http = FakeHttpHandler.Status(HttpStatusCode.InternalServerError);

        await _h.HandleAsync();

        Assert.Equal(1, Sum(_processed));
        Assert.Equal(1, Sum(_failed));
    }

    [Fact]
    public async Task Run_longer_than_the_threshold_counts_a_long_running_task()
    {
        _h.Http = TakesSeconds(_h, 31);

        await _h.HandleAsync();

        Assert.Equal(1, Sum(_longRunning));
        Assert.Equal(0, Sum(_failed));
    }

    [Fact]
    public async Task Time_out_at_the_deadline_counts_a_failed_task()
    {
        _h.Http = FakeHttpHandler.BlockUntilCancelled();
        _h.Run = RunnerHarness.RunPayload(deadlineIn: TimeSpan.FromSeconds(10));

        await _h.HandleAsync();

        Assert.Equal(1, Sum(_processed));
        Assert.Equal(1, Sum(_failed));
    }

    [Fact]
    public async Task Skipped_run_records_nothing()
    {
        _h.Run = RunnerHarness.RunPayload(deadlineIn: TimeSpan.FromMinutes(-1));

        await _h.HandleAsync();

        Assert.Empty(_processed.GetMeasurementSnapshot());
        Assert.Empty(_duration.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task Host_shutdown_during_the_call_records_nothing()
    {
        using var shutdown = new CancellationTokenSource();
        _h.Http = new FakeHttpHandler(async (_, ct) =>
        {
            await shutdown.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var result = await _h.CreateHandler().HandleAsync(_h.Message(), shutdown.Token);

        Assert.Equal(MessageDisposition.AlreadySettled, result);
        Assert.Empty(_processed.GetMeasurementSnapshot());
    }

    [Fact]
    public async Task Undelivered_RunCompleted_still_records_once()
    {
        _h.Run = RunnerHarness.RunPayload(deadlineIn: TimeSpan.FromSeconds(20));
        _h.PublishFails = n => n > 1;

        await _h.HandleAsync();

        Assert.Equal(1, Sum(_processed));
        Assert.Single(_duration.GetMeasurementSnapshot());
    }

    [Theory]
    [InlineData(30, 0)]
    [InlineData(31, 1)]
    public void Long_running_means_strictly_above_the_threshold(int seconds, long expected)
    {
        var metrics = new RunnerMetrics(_h.MeterFactory, new RunnerOptions { LongRunningThreshold = TimeSpan.FromSeconds(30) });

        metrics.RecordCompleted(JobRunStatus.Succeeded, TimeSpan.FromSeconds(seconds));

        Assert.Equal(expected, Sum(_longRunning));
    }
}
