using Google.Protobuf;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Contracts.Protobuf;

namespace JobScheduler.JobOrchestrator.Api.Contracts;

internal static class RunHistoryMapper
{
    public static RunHistoryPageResponse ToJson(Guid jobId, IReadOnlyList<JobRunView> runs, int take)
    {
        var items = new RunHistoryItemResponse[runs.Count];
        for (var i = 0; i < items.Length; i++)
        {
            var run = runs[i];
            items[i] = new RunHistoryItemResponse(
                run.Id,
                AsUtc(run.ScheduledFor),
                run.Status,
                run.StartedAt is { } started ? AsUtc(started) : null,
                run.FinishedAt is { } finished ? AsUtc(finished) : null,
                run.ErrorSummary);
        }

        return new RunHistoryPageResponse(jobId, items, NextBefore(runs, take));
    }

    public static RunHistoryPage ToProtobuf(Guid jobId, IReadOnlyList<JobRunView> runs, int take)
    {
        var page = new RunHistoryPage { JobId = ToBytes(jobId) };
        foreach (var run in runs)
        {
            var item = new RunHistoryItem
            {
                RunId = ToBytes(run.Id),
                ScheduledForUnixMs = ToUnixMs(run.ScheduledFor),
                Status = ToProtoStatus(run.Status),
            };
            if (run.StartedAt is { } started)
            {
                item.StartedAtUnixMs = ToUnixMs(started);
            }

            if (run.FinishedAt is { } finished)
            {
                item.FinishedAtUnixMs = ToUnixMs(finished);
            }

            if (run.ErrorSummary is { } error)
            {
                item.ErrorSummary = error;
            }

            page.Items.Add(item);
        }

        if (NextBefore(runs, take) is { } nextBefore)
        {
            page.NextBeforeUnixMs = ToUnixMs(nextBefore);
        }

        return page;
    }

    public static Guid ToGuid(ByteString bytes) => new(bytes.Span, bigEndian: true);

    public static DateTime FromUnixMs(long unixMs) => DateTimeOffset.FromUnixTimeMilliseconds(unixMs).UtcDateTime;

    public static JobRunStatus ToStatus(RunStatus status) => status switch
    {
        RunStatus.Pending => JobRunStatus.Pending,
        RunStatus.Running => JobRunStatus.Running,
        RunStatus.Succeeded => JobRunStatus.Succeeded,
        RunStatus.Failed => JobRunStatus.Failed,
        RunStatus.TimedOut => JobRunStatus.TimedOut,
        RunStatus.LockFailed => JobRunStatus.LockFailed,
        RunStatus.Cancelled => JobRunStatus.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    public static RunStatus ToProtoStatus(JobRunStatus status) => status switch
    {
        JobRunStatus.Pending => RunStatus.Pending,
        JobRunStatus.Running => RunStatus.Running,
        JobRunStatus.Succeeded => RunStatus.Succeeded,
        JobRunStatus.Failed => RunStatus.Failed,
        JobRunStatus.TimedOut => RunStatus.TimedOut,
        JobRunStatus.LockFailed => RunStatus.LockFailed,
        JobRunStatus.Cancelled => RunStatus.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, null),
    };

    private static DateTime? NextBefore(IReadOnlyList<JobRunView> runs, int take) =>
        runs.Count > 0 && runs.Count == take ? AsUtc(runs[^1].ScheduledFor) : null;

    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);

    private static long ToUnixMs(DateTime value) => new DateTimeOffset(AsUtc(value)).ToUnixTimeMilliseconds();

    // RFC 4122 byte order, not Guid.ToByteArray(): its mixed-endian layout breaks non-.NET clients.
    private static ByteString ToBytes(Guid value)
    {
        Span<byte> buffer = stackalloc byte[16];
        value.TryWriteBytes(buffer, bigEndian: true, out _);
        return ByteString.CopyFrom(buffer);
    }
}
