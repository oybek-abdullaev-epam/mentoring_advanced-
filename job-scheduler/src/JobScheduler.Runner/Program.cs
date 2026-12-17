using JobScheduler.Runner;

var builder = Host.CreateApplicationBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.IncludeScopes = true;
    o.TimestampFormat = "HH:mm:ss.fff ";
});

builder.Services.AddRunner(builder.Configuration);
builder.Services.AddRunnerTelemetry(builder.Configuration);

builder.Build().Run();
