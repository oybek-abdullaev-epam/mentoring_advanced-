using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScheduler.Dal.IntegrationTests;

public sealed record TestLogEntry(string Category, LogLevel Level, EventId EventId, string Message);

// Sends the DAL's logs to the output of the test that is running and keeps them per test, so a test can assert on
// them. TestContext.Current flows with the async context, so parallel tests do not see each other's lines.
public sealed class TestOutputLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentDictionary<string, ConcurrentQueue<TestLogEntry>> _entries = new();

    public ILogger CreateLogger(string categoryName) =>
        categoryName.StartsWith("JobScheduler.Dal", StringComparison.Ordinal) ? new TestLogger(this, categoryName) : NullLogger.Instance;

    public IReadOnlyList<TestLogEntry> ForCurrentTest() =>
        _entries.TryGetValue(CurrentTestId(), out var entries) ? [.. entries] : [];

    public void Dispose()
    {
    }

    private static string CurrentTestId() => TestContext.Current.Test?.UniqueID ?? "";

    private void Write(TestLogEntry entry, Exception? exception)
    {
        _entries.GetOrAdd(CurrentTestId(), _ => new()).Enqueue(entry);

        try
        {
            var shortCategory = entry.Category[(entry.Category.LastIndexOf('.') + 1)..];
            TestContext.Current.TestOutputHelper?.WriteLine($"[{entry.Level}] {shortCategory} {entry.EventId.Id}: {entry.Message}{(exception is null ? "" : $" ({exception.GetType().Name}: {exception.Message})")}");
        }
        catch (InvalidOperationException)
        {
            // A log line that arrives after its test has finished has no output to go to.
        }
    }

    private sealed class TestLogger(TestOutputLoggerProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel))
            {
                provider.Write(new TestLogEntry(category, logLevel, eventId, formatter(state, exception)), exception);
            }
        }
    }
}
