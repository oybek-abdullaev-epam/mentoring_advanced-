using System.Diagnostics.Metrics;
using JobScheduler.Dal.Contracts;

namespace JobScheduler.Runner;

internal sealed class RunnerMetrics
{
    public const string MeterName = "JobScheduler.Runner";

    private readonly TimeSpan _longRunningThreshold;
    private readonly Counter<long> _processed;
    private readonly Counter<long> _failed;
    private readonly Counter<long> _longRunning;
    private readonly Histogram<double> _duration;

    public RunnerMetrics(IMeterFactory meterFactory, RunnerOptions options)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        ArgumentNullException.ThrowIfNull(options);

        _longRunningThreshold = options.LongRunningThreshold;
        var meter = meterFactory.Create(MeterName);
        _processed = meter.CreateCounter<long>("runner.tasks.processed", "{task}", "Runs whose endpoint call finished, succeeded or failed.");
        _failed = meter.CreateCounter<long>("runner.tasks.failed", "{task}", "Runs that finished with status Failed.");
        _longRunning = meter.CreateCounter<long>("runner.tasks.long_running", "{task}", "Runs that took longer than Runner:LongRunningThreshold.");
        _duration = meter.CreateHistogram<double>("runner.task.duration", "ms", "Duration of a run, from start to the end of the endpoint call.");
    }

    // No tags on purpose: alerting needs a fixed, low number of time series.
    public void RecordCompleted(JobRunStatus status, TimeSpan duration)
    {
        _processed.Add(1);
        if (status == JobRunStatus.Failed)
        {
            _failed.Add(1);
        }

        if (duration > _longRunningThreshold)
        {
            _longRunning.Add(1);
        }

        _duration.Record(duration.TotalMilliseconds);
    }
}
