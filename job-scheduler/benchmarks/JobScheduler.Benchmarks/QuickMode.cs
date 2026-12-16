using System.Diagnostics;

namespace JobScheduler.Benchmarks;

internal static class QuickMode
{
    public static readonly int[] RecordCounts = [100, 500, 1000];

    private const int WarmUpIterations = 100;
    private static readonly TimeSpan MinWarmUp = TimeSpan.FromMilliseconds(500);
    private const int Iterations = 1000;

    public static void Run(MarkdownReport report)
    {
        var jobId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var rows = new List<string[]>();
        foreach (var count in RecordCounts)
        {
            var runs = HistoryDataGenerator.Generate(jobId, count);
            var json = Measure(Formats.JsonName, () => Formats.JsonSerialize(jobId, runs, count), b => Formats.JsonDeserialize(b));
            var proto = Measure(Formats.ProtobufName, () => Formats.ProtobufSerialize(jobId, runs, count), b => Formats.ProtobufDeserialize(b));
            foreach (var cell in new[] { json, proto })
            {
                rows.Add(
                [
                    cell.Format,
                    count.ToString(),
                    MarkdownReport.Int(cell.PayloadBytes),
                    MarkdownReport.Num(cell.SerializeMs),
                    MarkdownReport.Num(cell.DeserializeMs),
                    MarkdownReport.Num((double)cell.PayloadBytes / json.PayloadBytes, 2) + "x",
                ]);
            }
        }

        var body = $"Warm-up at least {WarmUpIterations} iterations and {MinWarmUp.TotalMilliseconds:0} ms, then {Iterations} timed iterations per cell (mean per call).\n\n"
            + "Serialize = mapper + serializer from the JobRunView list to bytes. Deserialize = bytes back to the format's object model.\n\n"
            + MarkdownReport.Table(["Format", "Records", "Payload (bytes)", "Serialize (ms)", "Deserialize (ms)", "Size vs JSON"], rows);
        report.Write("quick", body);
    }

    private static Cell Measure(string format, Func<byte[]> serialize, Action<byte[]> deserialize)
    {
        var payload = serialize();
        return new Cell(
            format,
            payload.Length,
            Time(() => serialize()),
            Time(() => deserialize(payload)));
    }

    private static double Time(Action action)
    {
        // Time-based as well: tiered JIT needs a few hundred ms of calls before it settles on optimized code.
        var warmUpStart = Stopwatch.GetTimestamp();
        for (var i = 0; i < WarmUpIterations || Stopwatch.GetElapsedTime(warmUpStart) < MinWarmUp; i++)
        {
            action();
        }

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < Iterations; i++)
        {
            action();
        }

        return Stopwatch.GetElapsedTime(start).TotalMilliseconds / Iterations;
    }

    private sealed record Cell(string Format, int PayloadBytes, double SerializeMs, double DeserializeMs);
}
