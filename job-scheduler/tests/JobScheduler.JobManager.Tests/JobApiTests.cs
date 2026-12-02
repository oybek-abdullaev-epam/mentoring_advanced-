using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using JobScheduler.Dal.Common;
using JobScheduler.Dal.Contracts;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace JobScheduler.JobManager.Tests;

public sealed class JobApiTests : IDisposable
{
    private const string UserHeader = "X-User-Id";
    private static readonly Guid User = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private readonly FakeJobService _service = new();
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public JobApiTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.ConfigureServices(s =>
            {
                s.RemoveAll<IJobService>();
                s.AddSingleton<IJobService>(_service);
            }));
        _client = _factory.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private static JobResult Result(Guid id) => new(
        id,
        "nightly",
        null,
        JobStatus.Active,
        ConcurrencyMode.Singleton,
        1,
        new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        new ScheduleCommand(ScheduleType.OneTime, new DateTime(2030, 1, 1, 2, 0, 0, DateTimeKind.Utc), null, null),
        new LaunchDetailsCommand("https://example.com/hook", LaunchHttpMethod.POST, null, null));

    private static string Body(string startAt = "2030-01-01T02:00:00Z") => $$"""
        {
          "name": "nightly",
          "concurrencyMode": "Singleton",
          "schedule": { "scheduleType": "OneTime", "startAt": "{{startAt}}" },
          "launchDetails": { "endpoint": "https://example.com/hook", "httpMethod": "POST" }
        }
        """;

    private static StringContent Json(string body) => new(body, System.Text.Encoding.UTF8, "application/json");

    private static Task<HttpResponseMessage> Send(HttpClient client, HttpRequestMessage request) =>
        client.SendAsync(request, TestContext.Current.CancellationToken);

    private HttpRequestMessage Request(HttpMethod method, string url, string? userId = null, string? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (userId is not null)
        {
            request.Headers.Add(UserHeader, userId);
        }

        if (body is not null)
        {
            request.Content = Json(body);
        }

        return request;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not-a-guid")]
    public async Task MissingOrInvalidUserHeader_Returns400(string? header)
    {
        var response = await Send(_client, Request(HttpMethod.Get, "/api/jobs", header));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Create_Returns201_WithLocation_AndStringEnums()
    {
        var id = Guid.NewGuid();
        _service.OnCreate = (_, _) => Result(id);

        var response = await Send(_client, Request(HttpMethod.Post, "/api/jobs", User.ToString(), Body()));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal($"/api/jobs/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal(User, _service.LastUserId);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("Active", json.RootElement.GetProperty("status").GetString());
        Assert.Equal("Singleton", json.RootElement.GetProperty("concurrencyMode").GetString());
        Assert.False(json.RootElement.TryGetProperty("consistency", out _));
    }

    [Fact]
    public async Task Create_WithValidationErrors_Returns400_WithFieldKeys()
    {
        _service.OnCreate = (_, _) => throw new JobValidationException(new Dictionary<string, string[]> { ["name"] = ["bad"] });

        var response = await Send(_client, Request(HttpMethod.Post, "/api/jobs", User.ToString(), Body()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal("bad", json.RootElement.GetProperty("errors").GetProperty("name")[0].GetString());
    }

    [Fact]
    public async Task Create_WithDuplicateName_Returns409()
    {
        _service.OnCreate = (u, _) => throw new DuplicateJobNameException(u, "nightly");

        var response = await Send(_client, Request(HttpMethod.Post, "/api/jobs", User.ToString(), Body()));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Create_WithStartAtWithoutZ_Returns400()
    {
        var factory = _factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
        {
            s.RemoveAll<IJobService>();
            s.AddJobManagerWithFakeRepository();
        }));
        using var client = factory.CreateClient();

        var response = await Send(client, Request(HttpMethod.Post, "/api/jobs", User.ToString(), Body("2030-01-01T02:00:00")));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.True(json.RootElement.GetProperty("errors").TryGetProperty("schedule.startAt", out _));
    }

    [Fact]
    public async Task Get_UnknownJob_Returns404()
    {
        var response = await Send(_client, Request(HttpMethod.Get, $"/api/jobs/{Guid.NewGuid()}", User.ToString()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Get_KnownJob_Returns200()
    {
        var id = Guid.NewGuid();
        _service.OnGet = (_, _) => Result(id);

        var response = await Send(_client, Request(HttpMethod.Get, $"/api/jobs/{id}", User.ToString()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(id, job.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task List_Returns200()
    {
        var response = await Send(_client, Request(HttpMethod.Get, "/api/jobs", User.ToString()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task OpenApi_DocumentsTheUserHeader_AndNoConsistency()
    {
        var text = await _client.GetStringAsync("/openapi/v1.json", TestContext.Current.CancellationToken);

        Assert.Contains(UserHeader, text);
        Assert.Contains("/api/jobs/{jobId}", text);
        Assert.DoesNotContain("onsistency", text);
    }
}

internal static class TestServiceExtensions
{
    // The real BL on top of a fake repository: the API must reject a StartAt without 'Z' through the BL rule.
    public static IServiceCollection AddJobManagerWithFakeRepository(this IServiceCollection services)
    {
        services.AddSingleton(Builders.Repository());
        services.AddJobManager();
        return services;
    }
}
