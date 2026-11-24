namespace JobScheduler.Dal.IntegrationTests;

public abstract class IntegrationTestBase(AzureSqlFixture fixture, ITestOutputHelper output) : IAsyncLifetime
{
    protected AzureSqlFixture Fixture { get; } = fixture;

    protected ITestOutputHelper Output { get; } = output;

    // The DAL's Debug lines of the running test (also written to its output).
    protected IReadOnlyList<TestLogEntry> Logs => Fixture.Logs.ForCurrentTest();

    protected TestDataCleaner Cleaner { get; } = new(fixture);

    protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => Cleaner.CleanAsync();
}
