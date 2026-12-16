using BenchmarkDotNet.Exporters;
using BenchmarkDotNet.Loggers;
using BenchmarkDotNet.Running;

namespace JobScheduler.Benchmarks;

// Not top-level statements: those would generate a second global Program that clashes with the API's `public partial class Program`.
internal static class BenchmarkCli
{
    private const string Usage = """
        Usage: dotnet run -c Release --project benchmarks/JobScheduler.Benchmarks -- <mode> [options]

        Modes:
          quick       Stopwatch table: payload size and (de)serialization time for JSON and Protobuf at 100/500/1000 records
          benchmark   BenchmarkDotNet run of the same serialization paths (with allocations)
          http        Real API on Kestrel loopback: status, content type and body bytes per format and take
          load        1,000 concurrent downloaders against the real API, one format after another

        Options:
          --out <dir>               also write <dir>/<mode>.md
          --users <n>               load: concurrent virtual users (default 1000)
          --requests-per-user <n>   load: sequential downloads per user (default 5)
          --take <n>                load: records per download, 1-1000 (default 1000)
        """;

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || !TryParse(args[1..], out var options))
        {
            Console.Error.WriteLine(Usage);
            return 1;
        }

        var report = new MarkdownReport(options.Out);
        switch (args[0])
        {
            case "quick":
                QuickMode.Run(report);
                break;
            case "benchmark":
                RunBenchmarkDotNet(report);
                break;
            case "http":
                await HttpMode.RunAsync(report);
                break;
            case "load":
                await LoadMode.RunAsync(report, new LoadOptions(options.Users, options.RequestsPerUser, options.Take));
                break;
            default:
                Console.Error.WriteLine(Usage);
                return 1;
        }

        return 0;
    }

    private static void RunBenchmarkDotNet(MarkdownReport report)
    {
        // Empty args: BenchmarkDotNet must not try to parse this tool's own options.
        var summary = BenchmarkRunner.Run<SerializationBenchmarks>();
        var log = new AccumulationLogger();
        MarkdownExporter.GitHub.ExportToLog(summary, log);
        report.Write("benchmark", log.GetLog());
    }

    private static bool TryParse(string[] args, out CliOptions options)
    {
        options = new CliOptions();
        for (var i = 0; i < args.Length; i += 2)
        {
            if (i + 1 >= args.Length)
            {
                return false;
            }

            var value = args[i + 1];
            switch (args[i])
            {
                case "--out":
                    options = options with { Out = value };
                    break;
                case "--users" when int.TryParse(value, out var users) && users > 0:
                    options = options with { Users = users };
                    break;
                case "--requests-per-user" when int.TryParse(value, out var perUser) && perUser > 0:
                    options = options with { RequestsPerUser = perUser };
                    break;
                case "--take" when int.TryParse(value, out var take) && take is >= 1 and <= 1000:
                    options = options with { Take = take };
                    break;
                default:
                    return false;
            }
        }

        return true;
    }

    private sealed record CliOptions(string? Out = null, int Users = 1000, int RequestsPerUser = 5, int Take = 1000);
}
