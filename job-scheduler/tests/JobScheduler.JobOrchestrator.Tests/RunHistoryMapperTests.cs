using Google.Protobuf;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Contracts;
using JobScheduler.JobOrchestrator.Api.Contracts.Protobuf;

namespace JobScheduler.JobOrchestrator.Tests;

public class RunHistoryMapperTests
{
    private static readonly Guid JobId = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private static JobRunView Run(int minute, JobRunStatus status = JobRunStatus.Succeeded, DateTime? started = null, DateTime? finished = null, string? error = null) => new()
    {
        Id = Guid.NewGuid(),
        JobId = JobId,
        ScheduledFor = Runs.ScheduledFor.AddMinutes(-minute),
        Status = status,
        StartedAt = started,
        FinishedAt = finished,
        ErrorSummary = error,
        CreatedAt = Runs.ScheduledFor,
    };

    public static TheoryData<JobRunStatus> AllStatuses() => new(Enum.GetValues<JobRunStatus>());

    [Theory]
    [MemberData(nameof(AllStatuses))]
    public void Status_MapsToDistinctProtoValueAndBack(JobRunStatus status)
    {
        var proto = RunHistoryMapper.ToProtoStatus(status);

        Assert.NotEqual(RunStatus.Unspecified, proto);
        Assert.Equal(status, RunHistoryMapper.ToStatus(proto));
    }

    [Fact]
    public void Status_ProtoValuesAreDistinct()
    {
        var mapped = Enum.GetValues<JobRunStatus>().Select(RunHistoryMapper.ToProtoStatus).ToArray();

        Assert.Equal(mapped.Length, mapped.Distinct().Count());
    }

    [Fact]
    public void Status_UnknownValues_Throw()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => RunHistoryMapper.ToProtoStatus((JobRunStatus)99));
        Assert.Throws<ArgumentOutOfRangeException>(() => RunHistoryMapper.ToStatus(RunStatus.Unspecified));
        Assert.Throws<ArgumentOutOfRangeException>(() => RunHistoryMapper.ToStatus((RunStatus)99));
    }

    [Fact]
    public void Guid_IsWrittenBigEndian_AndRoundTrips()
    {
        var guid = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
        var run = Run(0) with { Id = guid };

        var item = Assert.Single(RunHistoryMapper.ToProtobuf(JobId, [run], 20).Items);

        Assert.Equal(Convert.FromHexString("00112233445566778899aabbccddeeff"), item.RunId.ToByteArray());
        Assert.Equal(guid, RunHistoryMapper.ToGuid(item.RunId));
    }

    [Fact]
    public void UnspecifiedKindTimes_AreTreatedAsUtc()
    {
        var scheduled = new DateTime(2026, 12, 15, 10, 0, 0, 123, DateTimeKind.Unspecified);
        var started = scheduled.AddSeconds(1);
        var run = Run(0, started: started, finished: started.AddSeconds(2)) with { ScheduledFor = scheduled };
        var expectedMs = new DateTimeOffset(2026, 12, 15, 10, 0, 0, 123, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var json = Assert.Single(RunHistoryMapper.ToJson(JobId, [run], 20).Items);
        var proto = Assert.Single(RunHistoryMapper.ToProtobuf(JobId, [run], 20).Items);

        Assert.Equal(expectedMs, proto.ScheduledForUnixMs);
        Assert.Equal(expectedMs + 1000, proto.StartedAtUnixMs);
        Assert.Equal(expectedMs + 3000, proto.FinishedAtUnixMs);
        Assert.Equal(DateTimeKind.Utc, json.ScheduledFor.Kind);
        Assert.Equal(DateTimeKind.Utc, json.StartedAt!.Value.Kind);
        Assert.Equal(DateTimeKind.Utc, json.FinishedAt!.Value.Kind);
        Assert.Equal(scheduled, json.ScheduledFor);
        Assert.Equal(DateTimeKind.Utc, RunHistoryMapper.FromUnixMs(proto.ScheduledForUnixMs).Kind);
        Assert.Equal(json.ScheduledFor, RunHistoryMapper.FromUnixMs(proto.ScheduledForUnixMs));
    }

    [Fact]
    public void NullOptionals_AreUnsetInProto_AndNullInJson()
    {
        var run = Run(0, JobRunStatus.Pending);

        var json = Assert.Single(RunHistoryMapper.ToJson(JobId, [run], 20).Items);
        var proto = Assert.Single(RunHistoryMapper.ToProtobuf(JobId, [run], 20).Items);

        Assert.Null(json.StartedAt);
        Assert.Null(json.FinishedAt);
        Assert.Null(json.ErrorSummary);
        Assert.False(proto.HasStartedAtUnixMs);
        Assert.False(proto.HasFinishedAtUnixMs);
        Assert.False(proto.HasErrorSummary);
    }

    [Fact]
    public void PresentOptionals_AreSet()
    {
        var started = Runs.ScheduledFor.AddSeconds(1);
        var run = Run(0, JobRunStatus.Failed, started, started.AddSeconds(2), "HTTP 503");

        var json = Assert.Single(RunHistoryMapper.ToJson(JobId, [run], 20).Items);
        var proto = Assert.Single(RunHistoryMapper.ToProtobuf(JobId, [run], 20).Items);

        Assert.Equal("HTTP 503", json.ErrorSummary);
        Assert.Equal(JobRunStatus.Failed, json.Status);
        Assert.True(proto.HasStartedAtUnixMs);
        Assert.True(proto.HasFinishedAtUnixMs);
        Assert.Equal("HTTP 503", proto.ErrorSummary);
        Assert.Equal(RunStatus.Failed, proto.Status);
    }

    [Fact]
    public void NextBefore_IsSetOnlyForAFullPage()
    {
        var runs = new[] { Run(0), Run(1), Run(2) };

        var fullJson = RunHistoryMapper.ToJson(JobId, runs, 3);
        var fullProto = RunHistoryMapper.ToProtobuf(JobId, runs, 3);
        var shortJson = RunHistoryMapper.ToJson(JobId, runs, 4);
        var shortProto = RunHistoryMapper.ToProtobuf(JobId, runs, 4);

        Assert.Equal(runs[^1].ScheduledFor, fullJson.NextBefore);
        Assert.Equal(DateTimeKind.Utc, fullJson.NextBefore!.Value.Kind);
        Assert.True(fullProto.HasNextBeforeUnixMs);
        Assert.Equal(runs[^1].ScheduledFor, RunHistoryMapper.FromUnixMs(fullProto.NextBeforeUnixMs));
        Assert.Null(shortJson.NextBefore);
        Assert.False(shortProto.HasNextBeforeUnixMs);
    }

    [Fact]
    public void EmptyPage_HasNoNextBefore()
    {
        var json = RunHistoryMapper.ToJson(JobId, [], 20);
        var proto = RunHistoryMapper.ToProtobuf(JobId, [], 20);

        Assert.Empty(json.Items);
        Assert.Null(json.NextBefore);
        Assert.Empty(proto.Items);
        Assert.False(proto.HasNextBeforeUnixMs);
    }

    [Fact]
    public void JobId_IsOnThePage()
    {
        var runs = new[] { Run(0), Run(1) };

        var json = RunHistoryMapper.ToJson(JobId, runs, 20);
        var proto = RunHistoryMapper.ToProtobuf(JobId, runs, 20);

        Assert.Equal(JobId, json.JobId);
        Assert.Equal(JobId, RunHistoryMapper.ToGuid(proto.JobId));
        Assert.Equal(runs.Select(r => r.Id), json.Items.Select(i => i.RunId));
        Assert.Equal(runs.Select(r => r.Id), proto.Items.Select(i => RunHistoryMapper.ToGuid(i.RunId)));
    }

    [Fact]
    public void ProtobufPage_SurvivesSerializationRoundTrip()
    {
        var started = Runs.ScheduledFor.AddSeconds(1);
        var runs = new[]
        {
            Run(0, JobRunStatus.Failed, started, started.AddSeconds(2), "boom"),
            Run(1, JobRunStatus.Running, started),
            Run(2, JobRunStatus.Pending),
        };
        var page = RunHistoryMapper.ToProtobuf(JobId, runs, 3);

        var parsed = RunHistoryPage.Parser.ParseFrom(page.ToByteArray());

        Assert.Equal(page, parsed);
    }
}
