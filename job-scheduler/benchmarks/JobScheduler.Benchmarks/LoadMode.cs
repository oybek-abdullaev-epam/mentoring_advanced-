using System.Diagnostics;

namespace JobScheduler.Benchmarks;

internal sealed record LoadOptions(int Users, int RequestsPerUser, int Take);

internal static class LoadMode
{
    private const int WarmUpRequests = 50;

    public static async Task RunAsync(MarkdownReport report, LoadOptions options)
    {
        using var host = ApiHost.Start();
        using var client = new HttpClient(new SocketsHttpHandler
        {
            MaxConnectionsPerServer = options.Users,
            PooledConnectionLifetime = Timeout.InfiniteTimeSpan,
        })
        {
            Timeout = TimeSpan.FromMinutes(5),
        };

        var rows = new List<string[]>();
        var errors = new List<string>();
        foreach (var format in new[] { Formats.JsonName, Formats.ProtobufName })
        {
            var result = await MeasureAsync(client, host.HistoryUri(options.Take), format, options);
            rows.Add(
            [
                format,
                MarkdownReport.Int(result.Requests),
                MarkdownReport.Int(result.Errors),
                MarkdownReport.Num(result.Wall.TotalSeconds, 2),
                MarkdownReport.Num(result.Requests / result.Wall.TotalSeconds, 0),
                MarkdownReport.Num(result.P50, 1),
                MarkdownReport.Num(result.P95, 1),
                MarkdownReport.Num(result.P99, 1),
                MarkdownReport.Num(result.Max, 1),
                MarkdownReport.Num(result.Bytes / 1_000_000.0, 1),
                MarkdownReport.Num(result.Bytes / 1_000_000.0 / result.Wall.TotalSeconds, 1),
                MarkdownReport.Num(result.AllocatedPerRequest, 0),
                MarkdownReport.Num(result.CpuMsPerRequest, 3),
            ]);
            if (result.FirstError is not null)
            {
                errors.Add($"- {format}: {result.FirstError}");
            }
        }

        var body = $"{MarkdownReport.Int(options.Users)} concurrent users x {options.RequestsPerUser} sequential downloads of take={options.Take}, "
            + $"full body read, formats run one after another. Warm-up: {WarmUpRequests} requests.\n\n"
            + MarkdownReport.Table(
                [
                    "Format", "Requests", "Errors", "Wall (s)", "Req/s", "p50 (ms)", "p95 (ms)", "p99 (ms)", "Max (ms)",
                    "Received (MB)", "MB/s", "Server+client alloc B/req", "CPU ms/req",
                ],
                rows)
            + "\nNotes: client and server share one process, so allocation and CPU include the client. "
            + "Loopback has no NIC: throughput is CPU-bound on this machine, bandwidth limits must be derived from the byte counts. "
            + "New connections are opened inside the measured window.\n"
            + (errors.Count > 0 ? "\nFirst errors:\n" + string.Join('\n', errors) + "\n" : string.Empty);
        report.Write("load", body);
    }

    private static async Task<LoadResult> MeasureAsync(HttpClient client, Uri uri, string format, LoadOptions options)
    {
        await Parallel.ForAsync(0, WarmUpRequests, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (_, ct) =>
            await Downloader.GetAsync(client, uri, format, ct));

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        var latencies = new long[options.Users * options.RequestsPerUser];
        var errors = 0;
        string? firstError = null;
        long bytes = 0;
        var expectedContentType = Formats.ContentTypeOf(format);

        var allocatedBefore = GC.GetTotalAllocatedBytes(true);
        var cpuBefore = Process.GetCurrentProcess().TotalProcessorTime;
        var wallStart = Stopwatch.GetTimestamp();

        var users = Enumerable.Range(0, options.Users).Select(user => Task.Run(async () =>
        {
            for (var i = 0; i < options.RequestsPerUser; i++)
            {
                var slot = user * options.RequestsPerUser + i;
                var start = Stopwatch.GetTimestamp();
                try
                {
                    var result = await Downloader.GetAsync(client, uri, format);
                    latencies[slot] = Stopwatch.GetTimestamp() - start;
                    if (result.Status != 200 || result.ContentType != expectedContentType)
                    {
                        Interlocked.Increment(ref errors);
                        Interlocked.CompareExchange(ref firstError, $"status {result.Status}, content type {result.ContentType}", null);
                    }
                    else
                    {
                        Interlocked.Add(ref bytes, result.BytesRead);
                    }
                }
                catch (Exception ex)
                {
                    latencies[slot] = Stopwatch.GetTimestamp() - start;
                    Interlocked.Increment(ref errors);
                    Interlocked.CompareExchange(ref firstError, ex.GetType().Name + ": " + ex.Message, null);
                }
            }
        })).ToArray();
        await Task.WhenAll(users);

        var wall = Stopwatch.GetElapsedTime(wallStart);
        var cpu = Process.GetCurrentProcess().TotalProcessorTime - cpuBefore;
        var allocated = GC.GetTotalAllocatedBytes(true) - allocatedBefore;

        var requests = latencies.Length;
        Array.Sort(latencies);
        double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
        double Percentile(double p) => Ms(latencies[Math.Min(requests - 1, (int)Math.Ceiling(p * requests) - 1)]);

        return new LoadResult(
            requests,
            errors,
            wall,
            Percentile(0.50),
            Percentile(0.95),
            Percentile(0.99),
            Ms(latencies[^1]),
            bytes,
            (double)allocated / requests,
            cpu.TotalMilliseconds / requests,
            firstError);
    }

    private sealed record LoadResult(
        int Requests,
        int Errors,
        TimeSpan Wall,
        double P50,
        double P95,
        double P99,
        double Max,
        long Bytes,
        double AllocatedPerRequest,
        double CpuMsPerRequest,
        string? FirstError);
}
