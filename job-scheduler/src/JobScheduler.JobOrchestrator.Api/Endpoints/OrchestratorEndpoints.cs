using System.Globalization;
using JobScheduler.Dal.Contracts;
using JobScheduler.Dal.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Net.Http.Headers;

namespace JobScheduler.JobOrchestrator.Api.Endpoints;

internal static class OrchestratorEndpoints
{
    public static IEndpointRouteBuilder MapOrchestratorEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api")
            .AddEndpointFilter<EndpointLogScopeFilter>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPut("/snapshots/{jobId:guid}", UpsertSnapshotAsync).WithName("UpsertSnapshot").WithTags("Snapshots");
        group.MapGet("/snapshots/{jobId:guid}", GetSnapshotAsync).WithName("GetSnapshot").WithTags("Snapshots");

        group.MapGet("/shards", GetShards).WithName("GetShards").WithTags("Scheduler");
        group.MapPost("/shards/{shardId:int}/claims", ClaimAsync)
            .WithName("ClaimRuns")
            .WithTags("Scheduler")
            .ProducesProblem(StatusCodes.Status404NotFound);

        group.MapPost("/runs/{runId:guid}/status", ReportStatusAsync).WithName("ReportRunStatus").WithTags("Runs");
        group.MapGet("/runs/{runId:guid}", GetRunAsync).WithName("GetRun").WithTags("Runs");
        group.MapGet("/jobs/{jobId:guid}/runs", GetHistoryAsync)
            .WithName("GetRunHistory")
            .WithTags("Runs")
            .Produces<RunHistoryPageResponse>(StatusCodes.Status200OK, "application/json", ProtobufResult.ContentType);
        group.MapGet("/runs/overdue", GetOverdueAsync).WithName("GetOverdueRuns").WithTags("Runs");
        group.MapPost("/runs/overdue/timeout", TimeOutOverdueAsync).WithName("TimeOutOverdueRuns").WithTags("Runs");

        return app;
    }

    private static async Task<Results<Ok<SnapshotUpsertResponse>, ValidationProblem>> UpsertSnapshotAsync(
        Guid jobId,
        JobSnapshotPayload payload,
        ISnapshotService snapshots,
        CancellationToken ct)
    {
        if (payload.JobId != jobId)
        {
            return TypedResults.ValidationProblem(Error("jobId", "The JobId in the body must equal the id in the route."));
        }

        return TypedResults.Ok(new SnapshotUpsertResponse(await snapshots.UpsertAsync(payload, ct)));
    }

    private static async Task<Results<Ok<JobScheduleSnapshot>, NotFound>> GetSnapshotAsync(
        Guid jobId,
        ISnapshotService snapshots,
        CancellationToken ct)
    {
        var snapshot = await snapshots.GetAsync(jobId, ct);
        return snapshot is null ? TypedResults.NotFound() : TypedResults.Ok(snapshot);
    }

    private static Ok<ShardResponse[]> GetShards(ISchedulerService scheduler) =>
        TypedResults.Ok(scheduler.GetShards().Select(s => new ShardResponse(s.ShardId, s.FirstBucket, s.LastBucket)).ToArray());

    private static async Task<Ok<ClaimedRun[]>> ClaimAsync(
        int shardId,
        ISchedulerService scheduler,
        CancellationToken ct)
    {
        // An unknown shard throws ShardNotFoundException; the exception handler turns it into the 404.
        var claimed = await scheduler.ClaimAsync(shardId, ct);
        return TypedResults.Ok(claimed.ToArray());
    }

    private static async Task<Results<Ok<StatusReportResponse>, NotFound, Conflict<StatusConflictResponse>, UnprocessableEntity<StatusConflictResponse>, ValidationProblem>> ReportStatusAsync(
        Guid runId,
        StatusReportRequest request,
        IRunService runs,
        CancellationToken ct)
    {
        if (request.ScheduledFor.Kind != DateTimeKind.Utc)
        {
            return TypedResults.ValidationProblem(Error("scheduledFor", "scheduledFor must be UTC and end with 'Z'."));
        }

        var result = await runs.ReportStatusAsync(new RunKey(runId, request.JobId, request.ScheduledFor), request.Status, request.ErrorSummary, null, ct);
        return result.Outcome switch
        {
            StatusReportOutcome.Updated or StatusReportOutcome.AlreadyInState => TypedResults.Ok(new StatusReportResponse(result.Current!.Value)),
            StatusReportOutcome.Conflict => TypedResults.Conflict(new StatusConflictResponse(result.Current!.Value)),
            StatusReportOutcome.InvalidTransition => TypedResults.UnprocessableEntity(new StatusConflictResponse(result.Current!.Value)),
            _ => TypedResults.NotFound(),
        };
    }

    // scheduledFor is read as text: binding a DateTime would turn 'Z' into local time and hide the UTC check.
    private static async Task<Results<Ok<JobRunView>, NotFound, ValidationProblem>> GetRunAsync(
        Guid runId,
        Guid? jobId,
        string? scheduledFor,
        IRunService runs,
        CancellationToken ct)
    {
        var errors = new Dictionary<string, string[]>();
        if (jobId is null)
        {
            errors["jobId"] = ["jobId is required."];
        }

        if (!TryParseUtc(scheduledFor, out var scheduled))
        {
            errors["scheduledFor"] = ["scheduledFor is required and must be UTC, ending with 'Z'."];
        }

        if (errors.Count > 0)
        {
            return TypedResults.ValidationProblem(errors);
        }

        var run = await runs.GetRunAsync(new RunKey(runId, jobId!.Value, scheduled), ct);
        return run is null ? TypedResults.NotFound() : TypedResults.Ok(run);
    }

    // before is read as text for the same reason as scheduledFor above.
    private static async Task<Results<Ok<RunHistoryPageResponse>, ProtobufResult, ValidationProblem>> GetHistoryAsync(
        Guid jobId,
        string? before,
        HttpContext http,
        IRunService runs,
        CancellationToken ct,
        int take = 20)
    {
        DateTime? cursor = null;
        if (before is not null)
        {
            if (!TryParseUtc(before, out var parsed))
            {
                return TypedResults.ValidationProblem(Error("before", "before must be UTC, ending with 'Z'."));
            }

            cursor = parsed;
        }

        var page = await runs.GetHistoryAsync(jobId, take, cursor, ct);

        http.Response.Headers.Append(HeaderNames.Vary, HeaderNames.Accept);
        return http.Request.Headers.Accept.ToString().Contains(ProtobufResult.ContentType, StringComparison.OrdinalIgnoreCase)
            ? new ProtobufResult(RunHistoryMapper.ToProtobuf(jobId, page, take))
            : TypedResults.Ok(RunHistoryMapper.ToJson(jobId, page, take));
    }

    private static async Task<Ok<JobRunView[]>> GetOverdueAsync(IRunService runs, CancellationToken ct, int limit = 100) =>
        TypedResults.Ok((await runs.GetOverdueAsync(limit, ct)).ToArray());

    private static async Task<Ok<TimeOutSummary>> TimeOutOverdueAsync(IRunService runs, CancellationToken ct, int limit = 100) =>
        TypedResults.Ok(await runs.TimeOutOverdueAsync(limit, ct));

    private static bool TryParseUtc(string? text, out DateTime value)
    {
        value = default;
        return !string.IsNullOrWhiteSpace(text)
            && DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out value)
            && value.Kind == DateTimeKind.Utc;
    }

    private static Dictionary<string, string[]> Error(string field, string message) => new() { [field] = [message] };
}
