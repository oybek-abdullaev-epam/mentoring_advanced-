using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;

namespace JobScheduler.Benchmarks;

internal static class HistoryDataGenerator
{
    private static readonly DateTime Newest = new(2026, 12, 15, 10, 0, 0, DateTimeKind.Unspecified);

    private static readonly string[] ErrorTemplates =
    [
        "HTTP 503 from https://example.com/hook: ",
        "HTTP 500 from https://billing.internal.example.com/api/v2/jobs/run: ",
        "Timeout after 30000 ms calling https://example.com/webhook: ",
        "Connection refused by https://reports.example.com/export: ",
        "TLS handshake failed for https://partner.example.org/callback: ",
    ];

    private const string Alphabet = "abcdefghijklmnopqrstuvwxyz0123456789 ";

    // One run per minute going back from a fixed instant. DateTime kind is Unspecified, as Dapper returns it.
    public static IReadOnlyList<JobRunView> Generate(Guid jobId, int count, int seed = 42)
    {
        var random = new Random(seed);
        var runs = new JobRunView[count];
        for (var i = 0; i < count; i++)
        {
            var scheduledFor = Newest.AddMinutes(-i);
            var status = PickStatus(random.Next(100));
            var started = status is JobRunStatus.Pending or JobRunStatus.LockFailed
                ? (DateTime?)null
                : scheduledFor.AddMilliseconds(random.Next(0, 2001));
            var finished = status is JobRunStatus.Succeeded or JobRunStatus.Failed or JobRunStatus.TimedOut
                ? started!.Value.AddMilliseconds(random.Next(50, 5001))
                : (DateTime?)null;

            runs[i] = new JobRunView
            {
                Id = NextGuid(random),
                JobId = jobId,
                ScheduledFor = scheduledFor,
                Status = status,
                StartedAt = started,
                FinishedAt = finished,
                ErrorSummary = status is JobRunStatus.Failed or JobRunStatus.TimedOut ? NextError(random) : null,
                CreatedAt = scheduledFor,
            };
        }

        return runs;
    }

    private static JobRunStatus PickStatus(int roll) => roll switch
    {
        < 70 => JobRunStatus.Succeeded,
        < 85 => JobRunStatus.Failed,
        < 90 => JobRunStatus.TimedOut,
        < 95 => JobRunStatus.Running,
        < 98 => JobRunStatus.Pending,
        _ => JobRunStatus.LockFailed,
    };

    private static Guid NextGuid(Random random)
    {
        Span<byte> bytes = stackalloc byte[16];
        random.NextBytes(bytes);
        return new Guid(bytes);
    }

    private static string NextError(Random random)
    {
        var text = ErrorTemplates[random.Next(ErrorTemplates.Length)];
        var length = random.Next(40, 201);
        if (text.Length >= length)
        {
            return text[..length];
        }

        return string.Create(length, (text, random), static (span, state) =>
        {
            state.text.CopyTo(span);
            for (var i = state.text.Length; i < span.Length; i++)
            {
                span[i] = Alphabet[state.random.Next(Alphabet.Length)];
            }
        });
    }
}
