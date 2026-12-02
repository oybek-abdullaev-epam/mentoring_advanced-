using JobScheduler.JobManager.Api.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace JobScheduler.JobManager.Api.Endpoints;

internal static class JobEndpoints
{
    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/jobs")
            .WithTags("Jobs")
            .AddEndpointFilter<EndpointLogScopeFilter>()
            .ProducesProblem(StatusCodes.Status400BadRequest);

        group.MapPost("/", CreateAsync)
            .WithName("CreateJob")
            .ProducesProblem(StatusCodes.Status409Conflict);
        group.MapGet("/{jobId:guid}", GetAsync).WithName("GetJob");
        group.MapGet("/", ListAsync).WithName("ListJobs");

        return app;
    }

    private static async Task<Results<Created<JobResponse>, ValidationProblem>> CreateAsync(
        [FromHeader(Name = "X-User-Id")] Guid userId,
        CreateJobRequest request,
        IJobService jobs,
        CancellationToken ct)
    {
        var job = await jobs.CreateJobAsync(userId, request.ToCommand(), ct);
        return TypedResults.Created($"/api/jobs/{job.Id}", job.ToResponse());
    }

    private static async Task<Results<Ok<JobResponse>, NotFound>> GetAsync(
        [FromHeader(Name = "X-User-Id")] Guid userId,
        Guid jobId,
        IJobService jobs,
        CancellationToken ct)
    {
        var job = await jobs.GetJobAsync(userId, jobId, ct);
        return job is null ? TypedResults.NotFound() : TypedResults.Ok(job.ToResponse());
    }

    private static async Task<Ok<JobResponse[]>> ListAsync(
        [FromHeader(Name = "X-User-Id")] Guid userId,
        IJobService jobs,
        CancellationToken ct)
    {
        var list = await jobs.ListJobsAsync(userId, ct);
        return TypedResults.Ok(list.Select(j => j.ToResponse()).ToArray());
    }
}
