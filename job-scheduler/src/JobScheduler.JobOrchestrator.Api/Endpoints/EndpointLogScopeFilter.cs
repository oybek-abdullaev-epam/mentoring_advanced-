namespace JobScheduler.JobOrchestrator.Api.Endpoints;

// Puts the endpoint name on every log line of the request, so DAL lines 1001/1003/1006 show who caused them.
internal sealed class EndpointLogScopeFilter(ILogger<EndpointLogScopeFilter> logger) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        using (logger.BeginScope("Endpoint={Endpoint}", context.HttpContext.GetEndpoint()?.DisplayName))
        {
            return await next(context);
        }
    }
}
