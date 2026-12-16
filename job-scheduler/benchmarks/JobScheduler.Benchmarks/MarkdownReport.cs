using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;

namespace JobScheduler.Benchmarks;

internal sealed class MarkdownReport(string? outDirectory)
{
    public void Write(string mode, string body)
    {
        var text = Header(mode) + body;
        Console.WriteLine(text);
        if (outDirectory is null)
        {
            return;
        }

        Directory.CreateDirectory(outDirectory);
        var path = Path.Combine(outDirectory, mode + ".md");
        File.WriteAllText(path, text);
        Console.WriteLine($"Written to {path}");
    }

    public static string Table(string[] headers, IEnumerable<string[]> rows)
    {
        var sb = new StringBuilder();
        sb.Append("| ").AppendJoin(" | ", headers).AppendLine(" |");
        sb.Append("|").AppendJoin("|", headers.Select(_ => " --- ")).AppendLine("|");
        foreach (var row in rows)
        {
            sb.Append("| ").AppendJoin(" | ", row).AppendLine(" |");
        }

        return sb.ToString();
    }

    public static string Int(long value) => value.ToString("N0", CultureInfo.InvariantCulture);

    public static string Num(double value, int decimals = 3) => value.ToString("N" + decimals, CultureInfo.InvariantCulture);

    private static string Header(string mode)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# JobScheduler benchmark: {mode}").AppendLine();
        if (!IsOptimized())
        {
            sb.AppendLine("> **WARNING: this is not a Release build. The numbers are not valid. Use `dotnet run -c Release`.**").AppendLine();
        }

        sb.AppendLine($"- Date (UTC): {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- OS: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"- CPU: {CpuName()}");
        sb.AppendLine($"- Logical cores: {Environment.ProcessorCount}");
        sb.AppendLine($"- Runtime: {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"- Configuration: {(IsOptimized() ? "Release" : "Debug")}");
        sb.AppendLine();
        return sb.ToString();
    }

    private static bool IsOptimized() =>
        typeof(MarkdownReport).Assembly.GetCustomAttributes(typeof(DebuggableAttribute), false)
            is not [DebuggableAttribute { IsJITOptimizerDisabled: true }];

    private static string CpuName()
    {
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                return Run("sysctl", "-n machdep.cpu.brand_string");
            }

            if (OperatingSystem.IsLinux())
            {
                var line = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name", StringComparison.Ordinal));
                return line?.Split(':', 2)[1].Trim() ?? "unknown";
            }

            return Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "unknown";
        }
        catch (Exception)
        {
            return "unknown";
        }
    }

    private static string Run(string file, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true })!;
        var output = process.StandardOutput.ReadToEnd().Trim();
        process.WaitForExit();
        return output.Length > 0 ? output : "unknown";
    }
}
