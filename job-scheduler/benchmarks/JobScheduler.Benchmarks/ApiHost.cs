using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.Benchmarks;

// The real API (Program, endpoints, JSON options, ProtobufResult) on a Kestrel loopback socket; only the services are fakes.
internal sealed class ApiHost : IDisposable
{
    public static readonly Guid JobId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private readonly WebApplicationFactory<Program> _factory;

    private ApiHost(WebApplicationFactory<Program> factory, Uri baseAddress)
    {
        _factory = factory;
        BaseAddress = baseAddress;
    }

    public Uri BaseAddress { get; }

    public Uri HistoryUri(int take) => new(BaseAddress, $"/api/jobs/{JobId}/runs?take={take}");

    public static ApiHost Start()
    {
        var factory = new KestrelFactory();
        factory.UseKestrel(0);
        factory.StartServer();

        var address = factory.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        return new ApiHost(factory, new Uri(address));
    }

    public void Dispose() => _factory.Dispose();

    private sealed class KestrelFactory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            // Mvc.Testing resolves the content root from the solution layout and gets it wrong for projects under /benchmarks/.
            builder.UseContentRoot(AppContext.BaseDirectory);
            builder.UseEnvironment("Production");
            builder.UseSetting("Messaging:Enabled", "false");
            // appsettings.json sets Logging:LogLevel:Default=Information; a later configuration source wins over it.
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["Logging:LogLevel:Default"] = "Warning" }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<ISnapshotService>();
                services.RemoveAll<ISchedulerService>();
                services.RemoveAll<IRunService>();
                services.AddSingleton<ISnapshotService, StubSnapshotService>();
                services.AddSingleton<ISchedulerService, StubSchedulerService>();
                services.AddSingleton<IRunService>(new StubRunService(HistoryDataGenerator.Generate(JobId, 1000).ToArray()));
            });
        }
    }

    // Returns the newest `take` of the pre-generated runs for any request and ignores `before`: only the HTTP/serialization path is measured.
    private sealed class StubRunService(JobRunView[] data) : IRunService
    {
        public Task<IReadOnlyList<JobRunView>> GetHistoryAsync(Guid jobId, int take, DateTime? before, CancellationToken ct) =>
            take is < 1 or > 1000
                ? throw new OrchestratorValidationException("take", "take must be between 1 and 1000.")
                : Task.FromResult<IReadOnlyList<JobRunView>>(new ArraySegment<JobRunView>(data, 0, Math.Min(take, data.Length)));

        public Task<StatusReportResult> ReportStatusAsync(RunKey run, JobRunStatus next, string? errorSummary, DateTime? occurredAt, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<StatusEventOutcome> ApplyStatusEventAsync(
            RunKey run, JobRunStatus status, DateTime startedAt, DateTime? finishedAt, string? errorSummary, CancellationToken ct) =>
            throw new NotSupportedException();

        public Task<JobRunView?> GetRunAsync(RunKey run, CancellationToken ct) => Task.FromResult<JobRunView?>(null);

        public Task<IReadOnlyList<JobRunView>> GetOverdueAsync(int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<JobRunView>>([]);

        public Task<TimeOutSummary> TimeOutOverdueAsync(int limit, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class StubSnapshotService : ISnapshotService
    {
        public Task<SnapshotUpsertResult> UpsertAsync(JobSnapshotPayload payload, CancellationToken ct) => throw new NotSupportedException();

        public Task<JobScheduleSnapshot?> GetAsync(Guid jobId, CancellationToken ct) => Task.FromResult<JobScheduleSnapshot?>(null);
    }

    private sealed class StubSchedulerService : ISchedulerService
    {
        public Task<IReadOnlyList<ClaimedRun>> ClaimAsync(int shardId, CancellationToken ct) => throw new NotSupportedException();

        public IReadOnlyList<ShardInfo> GetShards() => [];
    }
}
