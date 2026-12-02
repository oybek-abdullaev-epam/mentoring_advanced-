using JobScheduler.Dal.Contracts;
using Microsoft.Extensions.Logging.Abstractions;

namespace JobScheduler.JobManager.Tests;

public sealed class JobValidatorTests
{
    private static async Task<JobValidationException> Invalid(CreateJobCommand command)
    {
        var service = new JobService(Builders.Repository(), NullLogger<JobService>.Instance);
        return await Assert.ThrowsAsync<JobValidationException>(() => service.CreateJobAsync(Guid.NewGuid(), command, CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task EmptyName_IsRejected(string name)
    {
        var ex = await Invalid(Builders.Command(name: name));

        Assert.Contains("name", ex.Errors.Keys);
    }

    [Fact]
    public async Task NameOver200Chars_IsRejected()
    {
        var ex = await Invalid(Builders.Command(name: new string('a', 201)));

        Assert.Contains("name", ex.Errors.Keys);
    }

    [Fact]
    public async Task NameOf200Chars_AfterTrim_IsAccepted()
    {
        var service = new JobService(Builders.Repository(), NullLogger<JobService>.Instance);

        await service.CreateJobAsync(Guid.NewGuid(), Builders.Command(name: " " + new string('a', 200) + " "), CancellationToken.None);
    }

    [Theory]
    [InlineData("http://example.com/hook")]
    [InlineData("/relative")]
    [InlineData("not a uri")]
    [InlineData("")]
    public async Task EndpointThatIsNotAbsoluteHttps_IsRejected(string endpoint)
    {
        var ex = await Invalid(Builders.Command(endpoint: endpoint));

        Assert.Contains("launchDetails.endpoint", ex.Errors.Keys);
    }

    [Theory]
    [InlineData(DateTimeKind.Unspecified)]
    [InlineData(DateTimeKind.Local)]
    public async Task StartAtThatIsNotUtc_IsRejected(DateTimeKind kind)
    {
        var ex = await Invalid(Builders.Command(startAt: new DateTime(2030, 1, 1, 2, 0, 0, kind)));

        Assert.Contains("schedule.startAt", ex.Errors.Keys);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Recurring_WithoutPositiveStepSize_IsRejected(int? size)
    {
        var ex = await Invalid(Builders.Command(size: size));

        Assert.Contains("schedule.repeatStepSize", ex.Errors.Keys);
    }

    [Fact]
    public async Task Recurring_WithoutUnit_IsRejected()
    {
        var ex = await Invalid(Builders.Command(unit: null));

        Assert.Contains("schedule.repeatStepUnit", ex.Errors.Keys);
    }

    [Fact]
    public async Task OneTime_WithRepeatFields_IsRejected()
    {
        var ex = await Invalid(Builders.Command(type: ScheduleType.OneTime, size: 1, unit: RepeatStepUnit.Day));

        Assert.Contains("schedule.repeatStepSize", ex.Errors.Keys);
        Assert.Contains("schedule.repeatStepUnit", ex.Errors.Keys);
    }

    [Fact]
    public async Task OneTime_WithoutRepeatFields_IsAccepted()
    {
        var service = new JobService(Builders.Repository(), NullLogger<JobService>.Instance);

        await service.CreateJobAsync(Guid.NewGuid(), Builders.Command(type: ScheduleType.OneTime, size: null, unit: null), CancellationToken.None);
    }

    [Fact]
    public async Task AllErrorsAreReportedTogether()
    {
        var ex = await Invalid(Builders.Command(name: "", endpoint: "http://x", size: 0));

        Assert.Equal(["launchDetails.endpoint", "name", "schedule.repeatStepSize"], ex.Errors.Keys.Order());
    }
}
