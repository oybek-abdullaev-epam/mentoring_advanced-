using System.Text.Json;
using JobScheduler.Dal.Connections;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobDetails;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace JobScheduler.JobManager.Tests;

public sealed class JobServiceTests
{
    private static readonly Guid User = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly IJobRepository _repo = Builders.Repository();

    private JobService CreateService() => new(_repo, NullLogger<JobService>.Instance);

    private JobDetailsView GivenJob(JobDetailsView view)
    {
        _repo.GetJobAsync(view.Id, Arg.Any<ConsistencyLevel>(), Arg.Any<CancellationToken>()).Returns(view);
        return view;
    }

    [Fact]
    public async Task GetJob_UsesReadAfterWrite()
    {
        var job = GivenJob(Builders.View(User));

        await CreateService().GetJobAsync(User, job.Id, CancellationToken.None);

        await _repo.Received(1).GetJobAsync(job.Id, ConsistencyLevel.ReadAfterWrite, Arg.Any<CancellationToken>());
        Assert.Equal([nameof(IJobRepository.GetJobAsync)], _repo.CallNames());
    }

    [Fact]
    public async Task ListJobs_UsesReadAfterWrite()
    {
        await CreateService().ListJobsAsync(User, CancellationToken.None);

        await _repo.Received(1).ListJobsByUserAsync(User, ConsistencyLevel.ReadAfterWrite, Arg.Any<CancellationToken>());
        Assert.Equal([nameof(IJobRepository.ListJobsByUserAsync)], _repo.CallNames());
    }

    [Fact]
    public async Task GetJob_ReturnsJob_ForItsOwner()
    {
        var job = GivenJob(Builders.View(User));

        var result = await CreateService().GetJobAsync(User, job.Id, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(job.Id, result.Id);
        Assert.Equal(3, result.Version);
    }

    [Fact]
    public async Task GetJob_ReturnsNull_WhenMissing()
    {
        var result = await CreateService().GetJobAsync(User, Guid.NewGuid(), CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetJob_ReturnsNull_ForAnotherUsersJob()
    {
        var job = GivenJob(Builders.View(Guid.NewGuid()));

        var result = await CreateService().GetJobAsync(User, job.Id, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task GetJob_ReturnsNull_ForDeletedJob()
    {
        var job = GivenJob(Builders.View(User, JobStatus.Deleted));

        var result = await CreateService().GetJobAsync(User, job.Id, CancellationToken.None);

        Assert.Null(result);
    }

    [Fact]
    public async Task ListJobs_KeepsDalOrder()
    {
        var first = Builders.View(User);
        var second = Builders.View(User);
        _repo.ListJobsByUserAsync(User, Arg.Any<ConsistencyLevel>(), Arg.Any<CancellationToken>()).Returns([first, second]);

        var result = await CreateService().ListJobsAsync(User, CancellationToken.None);

        Assert.Equal([first.Id, second.Id], result.Select(j => j.Id));
    }

    [Fact]
    public async Task CreateJob_SerializesHeadersAndPayload_AndParsesThemBack()
    {
        using var doc = JsonDocument.Parse("""{"report":"daily","n":2}""");
        var command = Builders.Command(
            headers: new Dictionary<string, string> { ["X-Api-Key"] = "k" },
            payload: doc.RootElement);

        var result = await CreateService().CreateJobAsync(User, command, CancellationToken.None);

        var created = _repo.CreatedJob();
        Assert.Equal("""{"X-Api-Key":"k"}""", created.LaunchDetails.Headers);
        Assert.Equal("""{"report":"daily","n":2}""", created.LaunchDetails.Payload);
        Assert.Equal("k", result.LaunchDetails.Headers!["X-Api-Key"]);
        Assert.Equal(2, result.LaunchDetails.Payload!.Value.GetProperty("n").GetInt32());
    }

    [Fact]
    public async Task CreateJob_StoresNoHeadersOrPayload_WhenAbsent()
    {
        var result = await CreateService().CreateJobAsync(User, Builders.Command(), CancellationToken.None);

        var created = _repo.CreatedJob();
        Assert.Null(created.LaunchDetails.Headers);
        Assert.Null(created.LaunchDetails.Payload);
        Assert.Null(result.LaunchDetails.Headers);
        Assert.Null(result.LaunchDetails.Payload);
    }

    [Fact]
    public async Task CreateJob_TrimsName_AndPassesUser()
    {
        await CreateService().CreateJobAsync(User, Builders.Command(name: "  nightly  "), CancellationToken.None);

        var created = _repo.CreatedJob();
        Assert.Equal("nightly", created.Name);
        Assert.Equal(User, created.UserId);
    }

    [Fact]
    public async Task CreateJob_DoesNotRead()
    {
        await CreateService().CreateJobAsync(User, Builders.Command(), CancellationToken.None);

        Assert.Equal([nameof(IJobRepository.CreateJobAsync)], _repo.CallNames());
    }
}
