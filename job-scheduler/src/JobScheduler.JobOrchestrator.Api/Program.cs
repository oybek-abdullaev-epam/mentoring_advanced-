using System.Text.Json.Serialization;
using JobScheduler.Dal.DependencyInjection;
using JobScheduler.JobOrchestrator;
using JobScheduler.JobOrchestrator.Api;
using JobScheduler.JobOrchestrator.Api.Endpoints;
using JobScheduler.JobOrchestrator.Api.Workers;
using JobScheduler.Messaging;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.IncludeScopes = true;
    o.TimestampFormat = "HH:mm:ss.fff ";
});

builder.Services.AddJobSchedulerDal(builder.Configuration);
builder.Services.AddJobOrchestrator(builder.Configuration);
builder.Services.AddJobSchedulerMessaging(builder.Configuration);
builder.Services.AddOrchestratorWorkers(builder.Configuration);
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<OrchestratorExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

app.UseExceptionHandler();
app.MapOpenApi();

if (app.Environment.IsDevelopment())
{
    app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "Job Orchestrator v1"));
}

app.MapOrchestratorEndpoints();

app.Run();

public partial class Program;
