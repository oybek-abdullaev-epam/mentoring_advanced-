using System.Text.Json.Serialization;
using JobScheduler.Dal.DependencyInjection;
using JobScheduler.JobManager;
using JobScheduler.JobManager.Api;
using JobScheduler.JobManager.Api.Endpoints;
using JobScheduler.JobManager.Api.Workers;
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
builder.Services.AddJobManager();
builder.Services.AddJobSchedulerMessaging(builder.Configuration);
builder.Services.AddJobOutboxRelay(builder.Configuration);
builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<JobExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

app.UseExceptionHandler();
app.MapOpenApi();

if (app.Environment.IsDevelopment())
{
    app.UseSwaggerUI(o => o.SwaggerEndpoint("/openapi/v1.json", "Job Manager v1"));
}

app.MapJobEndpoints();

app.Run();

public partial class Program;
