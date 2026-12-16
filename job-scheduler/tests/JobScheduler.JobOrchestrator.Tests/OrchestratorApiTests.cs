using System.Net;
using System.Text;
using System.Text.Json;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Contracts;
using JobScheduler.JobOrchestrator.Api.Contracts.Protobuf;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.JobOrchestrator.Tests;

public sealed class OrchestratorApiTests : IDisposable
{
    private readonly FakeSnapshotService _snapshots = new();
    private readonly FakeRunService _runs = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public OrchestratorApiTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.RemoveAll<ISnapshotService>();
                s.RemoveAll<ISchedulerService>();
                s.RemoveAll<IRunService>();
                s.AddSingleton<ISnapshotService>(_snapshots);
                s.AddSingleton<ISchedulerService>(new FakeSchedulerService());
                s.AddSingleton<IRunService>(_runs);
            }));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static string SnapshotBody(Guid jobId) => $$"""
        {
          "jobId": "{{jobId}}",
          "userId": "{{Guid.NewGuid()}}",
          "version": 1,
          "status": "Active",
          "concurrencyMode": "Singleton",
          "scheduleType": "OneTime",
          "startAt": "2020-01-01T00:00:00Z",
          "launchDetails": { "endpoint": "https://example.com/hook", "httpMethod": "POST" }
        }
        """;

    private static string StatusBody(string scheduledFor = "2030-01-01T00:00:00Z", string status = "Running") => $$"""
        { "jobId": "{{Guid.NewGuid()}}", "scheduledFor": "{{scheduledFor}}", "status": "{{status}}" }
        """;

    private async Task<JsonElement> ReadJson(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return doc.RootElement.Clone();
    }

    [Fact]
    public async Task UpsertSnapshot_RouteAndBodyJobIdMismatch_Returns400()
    {
        var response = await _client.PutAsync($"/api/snapshots/{Guid.NewGuid()}", Json(SnapshotBody(Guid.NewGuid())), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_snapshots.Upserts);
    }

    [Fact]
    public async Task UpsertSnapshot_MatchingIds_Returns200_WithTheResultAsAString()
    {
        var jobId = Guid.NewGuid();

        var response = await _client.PutAsync($"/api/snapshots/{jobId}", Json(SnapshotBody(jobId)), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Inserted", (await ReadJson(response)).GetProperty("result").GetString());
    }

    [Fact]
    public async Task GetSnapshot_Unknown_Returns404()
    {
        var response = await _client.GetAsync($"/api/snapshots/{Guid.NewGuid()}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Shards_ListIdsAndBuckets()
    {
        var shards = await ReadJson(await _client.GetAsync("/api/shards", TestContext.Current.CancellationToken));

        Assert.Equal(0, shards[0].GetProperty("shardId").GetInt32());
        Assert.Equal(63, shards[0].GetProperty("lastBucket").GetInt32());
    }

    [Fact]
    public async Task Claim_UnknownShard_Returns404()
    {
        var response = await _client.PostAsync("/api/shards/9/claims", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Claim_KnownShard_Returns200()
    {
        var response = await _client.PostAsync("/api/shards/0/claims", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(StatusReportOutcome.Updated, HttpStatusCode.OK)]
    [InlineData(StatusReportOutcome.AlreadyInState, HttpStatusCode.OK)]
    [InlineData(StatusReportOutcome.NotFound, HttpStatusCode.NotFound)]
    [InlineData(StatusReportOutcome.Conflict, HttpStatusCode.Conflict)]
    [InlineData(StatusReportOutcome.InvalidTransition, HttpStatusCode.UnprocessableEntity)]
    public async Task ReportStatus_MapsTheOutcomeToAStatusCode(StatusReportOutcome outcome, HttpStatusCode expected)
    {
        _runs.Report = new StatusReportResult(outcome, outcome == StatusReportOutcome.NotFound ? null : JobRunStatus.Succeeded);

        var response = await _client.PostAsync($"/api/runs/{Guid.NewGuid()}/status", Json(StatusBody()), TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
    }

    [Fact]
    public async Task ReportStatus_Conflict_CarriesTheCurrentStatus()
    {
        _runs.Report = new StatusReportResult(StatusReportOutcome.Conflict, JobRunStatus.TimedOut);

        var response = await _client.PostAsync($"/api/runs/{Guid.NewGuid()}/status", Json(StatusBody()), TestContext.Current.CancellationToken);

        Assert.Equal("TimedOut", (await ReadJson(response)).GetProperty("current").GetString());
    }

    [Fact]
    public async Task ReportStatus_InvalidTransition_CarriesTheCurrentStatus()
    {
        _runs.Report = new StatusReportResult(StatusReportOutcome.InvalidTransition, JobRunStatus.Pending);

        var response = await _client.PostAsync($"/api/runs/{Guid.NewGuid()}/status", Json(StatusBody(status: "Succeeded")), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("Pending", (await ReadJson(response)).GetProperty("current").GetString());
    }

    [Theory]
    [InlineData("2030-01-01T00:00:00")]
    [InlineData("2030-01-01T00:00:00+02:00")]
    public async Task ReportStatus_NonUtcScheduledFor_Returns400_WithoutCallingTheBl(string scheduledFor)
    {
        var response = await _client.PostAsync($"/api/runs/{Guid.NewGuid()}/status", Json(StatusBody(scheduledFor)), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(_runs.LastReported);
    }

    [Fact]
    public async Task ReportStatus_UtcScheduledFor_ReachesTheBl_AsUtc()
    {
        await _client.PostAsync($"/api/runs/{Guid.NewGuid()}/status", Json(StatusBody()), TestContext.Current.CancellationToken);

        Assert.Equal(DateTimeKind.Utc, _runs.LastReported!.Value.ScheduledFor.Kind);
        Assert.Equal(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), _runs.LastReported.Value.ScheduledFor);
    }

    [Theory]
    [InlineData("jobId={0}&scheduledFor=2030-01-01T00:00:00")]
    [InlineData("jobId={0}")]
    [InlineData("scheduledFor=2030-01-01T00:00:00Z")]
    public async Task GetRun_MissingOrNonUtcQuery_Returns400(string query)
    {
        var response = await _client.GetAsync($"/api/runs/{Guid.NewGuid()}?{string.Format(query, Guid.NewGuid())}", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(_runs.LastRead);
    }

    [Fact]
    public async Task GetRun_UtcQuery_ReachesTheBl_AsUtc_AndUnknownRunIs404()
    {
        var jobId = Guid.NewGuid();

        var response = await _client.GetAsync($"/api/runs/{Guid.NewGuid()}?jobId={jobId}&scheduledFor=2030-01-01T00:00:00Z", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(DateTimeKind.Utc, _runs.LastRead!.Value.ScheduledFor.Kind);
        Assert.Equal(jobId, _runs.LastRead.Value.JobId);
    }

    [Fact]
    public async Task History_TakeOutOfRange_Returns400()
    {
        var response = await _client.GetAsync($"/api/jobs/{Guid.NewGuid()}/runs?take=1001", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task History_DefaultsApply_Returns200()
    {
        var response = await _client.GetAsync($"/api/jobs/{Guid.NewGuid()}/runs", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private static JobRunView[] HistoryOf(Guid jobId, int count) =>
        [.. Enumerable.Range(0, count).Select(i => new JobRunView
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            ScheduledFor = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Unspecified).AddMinutes(-i),
            Status = i == 0 ? JobRunStatus.Failed : JobRunStatus.Succeeded,
            StartedAt = new DateTime(2030, 1, 1, 0, 0, 1, DateTimeKind.Unspecified).AddMinutes(-i),
            FinishedAt = new DateTime(2030, 1, 1, 0, 0, 2, DateTimeKind.Unspecified).AddMinutes(-i),
            ErrorSummary = i == 0 ? "HTTP 503" : null,
            Deadline = new DateTime(2030, 1, 1, 0, 15, 0, DateTimeKind.Unspecified),
            ServiceBusSequenceNumber = 7,
            CreatedAt = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Unspecified),
        })];

    private Task<HttpResponseMessage> GetHistory(Guid jobId, string query = "", string? accept = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"/api/jobs/{jobId}/runs{query}");
        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        return _client.SendAsync(request, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task History_Default_ReturnsTheJsonPage()
    {
        var jobId = Guid.NewGuid();
        _runs.HistoryRuns = HistoryOf(jobId, 3);

        var response = await GetHistory(jobId, "?take=3");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", response.Headers.Vary);
        var page = await ReadJson(response);
        Assert.Equal(jobId, page.GetProperty("jobId").GetGuid());
        Assert.EndsWith("Z", page.GetProperty("nextBefore").GetString());
        var items = page.GetProperty("items");
        Assert.Equal(3, items.GetArrayLength());
        var first = items[0];
        Assert.Equal(["runId", "scheduledFor", "status", "startedAt", "finishedAt", "errorSummary"], first.EnumerateObject().Select(p => p.Name));
        Assert.Equal("Failed", first.GetProperty("status").GetString());
        Assert.Equal("2030-01-01T00:00:00Z", first.GetProperty("scheduledFor").GetString());
        Assert.EndsWith("Z", first.GetProperty("startedAt").GetString());
        Assert.EndsWith("Z", first.GetProperty("finishedAt").GetString());
    }

    [Fact]
    public async Task History_ProtobufAccept_ReturnsTheProtobufPage()
    {
        var jobId = Guid.NewGuid();
        var data = HistoryOf(jobId, 3);
        _runs.HistoryRuns = data;

        var response = await GetHistory(jobId, "?take=3", "application/x-protobuf");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/x-protobuf", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", response.Headers.Vary);
        var bytes = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
        var page = RunHistoryPage.Parser.ParseFrom(bytes);
        Assert.Equal(jobId, RunHistoryMapper.ToGuid(page.JobId));
        Assert.Equal(3, page.Items.Count);
        Assert.Equal(data[0].Id, RunHistoryMapper.ToGuid(page.Items[0].RunId));
        Assert.True(page.HasNextBeforeUnixMs);
    }

    [Theory]
    [InlineData("application/json, application/x-protobuf;q=0.9", "application/x-protobuf")]
    [InlineData("Application/X-Protobuf", "application/x-protobuf")]
    [InlineData("*/*", "application/json")]
    [InlineData("application/json", "application/json")]
    [InlineData("text/plain", "application/json")]
    public async Task History_AcceptNegotiation(string accept, string expectedContentType)
    {
        var response = await GetHistory(Guid.NewGuid(), accept: accept);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedContentType, response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Accept", response.Headers.Vary);
    }

    [Fact]
    public async Task History_MaxTake_IsAccepted()
    {
        var response = await GetHistory(Guid.NewGuid(), "?take=1000");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1000, _runs.LastHistoryTake);
    }

    [Fact]
    public async Task History_BeforeWithoutZ_Returns400_AndSkipsTheService()
    {
        var response = await GetHistory(Guid.NewGuid(), "?before=2030-01-01T00:00:00");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await ReadJson(response);
        Assert.True(problem.GetProperty("errors").TryGetProperty("before", out _));
        Assert.Equal(0, _runs.HistoryCalls);
    }

    [Fact]
    public async Task History_ValidBefore_ReachesTheServiceAsUtc()
    {
        var response = await GetHistory(Guid.NewGuid(), "?before=2030-01-01T00:00:00Z");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc), _runs.LastHistoryBefore);
        Assert.Equal(DateTimeKind.Utc, _runs.LastHistoryBefore!.Value.Kind);
    }

    [Fact]
    public async Task History_NoBefore_PassesNull()
    {
        await GetHistory(Guid.NewGuid());

        Assert.Null(_runs.LastHistoryBefore);
        Assert.Equal(20, _runs.LastHistoryTake);
    }

    [Fact]
    public async Task History_ShortPage_HasNoNextBefore()
    {
        var jobId = Guid.NewGuid();
        _runs.HistoryRuns = HistoryOf(jobId, 2);

        var json = await ReadJson(await GetHistory(jobId, "?take=3"));
        var protobuf = await GetHistory(jobId, "?take=3", "application/x-protobuf");
        var page = RunHistoryPage.Parser.ParseFrom(await protobuf.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));

        Assert.Equal(JsonValueKind.Null, json.GetProperty("nextBefore").ValueKind);
        Assert.False(page.HasNextBeforeUnixMs);
    }

    [Fact]
    public async Task OpenApi_History_ListsBothContentTypes()
    {
        var doc = JsonDocument.Parse(await _client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken));

        var op = doc.RootElement.GetProperty("paths").GetProperty("/api/jobs/{jobId}/runs").GetProperty("get");
        var content = op.GetProperty("responses").GetProperty("200").GetProperty("content");

        Assert.True(content.TryGetProperty("application/json", out _));
        Assert.True(content.TryGetProperty("application/x-protobuf", out _));
    }

    [Fact]
    public async Task Overdue_Returns200_AndTimeOutReturnsTheSummary()
    {
        var overdue = await _client.GetAsync("/api/runs/overdue", TestContext.Current.CancellationToken);
        var timeout = await _client.PostAsync("/api/runs/overdue/timeout", null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, overdue.StatusCode);
        var summary = await ReadJson(timeout);
        Assert.Equal(2, summary.GetProperty("candidates").GetInt32());
        Assert.Equal(1, summary.GetProperty("timedOut").GetInt32());
        Assert.Equal(1, summary.GetProperty("skipped").GetInt32());
    }

    [Fact]
    public async Task OpenApi_ListsEveryRoute_AndNeverMentionsConsistency()
    {
        var text = await _client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        foreach (var path in new[]
        {
            "/api/snapshots/{jobId}",
            "/api/shards",
            "/api/shards/{shardId}/claims",
            "/api/runs/{runId}/status",
            "/api/runs/{runId}",
            "/api/jobs/{jobId}/runs",
            "/api/runs/overdue",
            "/api/runs/overdue/timeout",
        })
        {
            Assert.Contains($"\"{path}\"", text);
        }

        Assert.DoesNotContain("onsistency", text);
    }
}
