namespace JobScheduler.Benchmarks;

internal static class HttpMode
{
    public static async Task RunAsync(MarkdownReport report)
    {
        using var host = ApiHost.Start();
        using var client = new HttpClient();
        var rows = new List<string[]>();
        foreach (var take in QuickMode.RecordCounts)
        {
            long jsonBytes = 0;
            foreach (var format in new[] { Formats.JsonName, Formats.ProtobufName })
            {
                var result = await Downloader.GetAsync(client, host.HistoryUri(take), format);
                if (format == Formats.JsonName)
                {
                    jsonBytes = result.BytesRead;
                }

                rows.Add(
                [
                    format,
                    take.ToString(),
                    result.Status.ToString(),
                    result.ContentType ?? "-",
                    result.ContentLength is { } length ? MarkdownReport.Int(length) : "n/a (chunked)",
                    MarkdownReport.Int(result.BytesRead),
                    MarkdownReport.Num((double)result.BytesRead / jsonBytes, 2) + "x",
                ]);
            }
        }

        var body = "Real API on Kestrel loopback, fake IRunService, no response compression, one request per cell.\n\n"
            + MarkdownReport.Table(
                ["Format", "Take", "Status", "Content-Type", "Content-Length", "Body bytes read", "Size vs JSON"],
                rows);
        report.Write("http", body);
    }
}
