using System.Net;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure.Integrations;
using KnowledgeAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class SampleHealthProbeTests
{
    private static readonly ToolInvocationContext Context = new(
        "tenant-a", "alice",
        new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string>(), false),
        Guid.NewGuid());

    private static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-12-30T10:00:00Z");
    private static readonly DeploymentInfo ReadyDeployment =
        new("payments-api", "knowledge-agent-demo/payments-api:1.0.0", 2, 2, "Available", Now.AddMinutes(-1));

    [Fact]
    public async Task SampleHealthReportsLiveHealthyStatusAndDeploymentContext()
    {
        var handler = new RouteHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/status" => Json(HttpStatusCode.OK, StatusBody("healthy", "Sample service is healthy.",
                observedAt: "2026-12-30T09:59:55Z")),
            "/readyz" => Json(HttpStatusCode.OK, """{"ready":true,"service":"payments-api"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var probe = CreateProbe(handler, new StubDeployments(ReadyDeployment));
        var catalog = new ServiceHealth("tenant-a", "payments-api", "degraded",
            "Seeded catalog says elevated 503 rate.", Now.AddHours(-1));

        var health = await probe.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(health);
        Assert.Equal("healthy", health!.Status);
        Assert.False(health.Stale);
        Assert.Contains("live sample service", health.Source, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Version 1.0.0", health.Summary);
        Assert.Contains("Replica payments-api-pod-1", health.Summary);
        Assert.Contains(health.Dependencies!, dependency =>
            dependency.Name == "deployment payments-api" && dependency.Status == "Available" &&
            dependency.Summary!.Contains("2/2 ready", StringComparison.Ordinal));
        Assert.Contains(health.Dependencies!, dependency =>
            dependency.Name == "readiness /readyz" && dependency.Status == "ready");

        var tool = new GetServiceHealthTool(new StubServiceStore(catalog), probe);
        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("payments-api: healthy", result.Observation);
        Assert.Contains("live sample service", result.Observation);
        Assert.Contains("deployment payments-api Available", result.Observation);
        Assert.Contains("2/2 ready", result.Observation);
        Assert.DoesNotContain("catalog", result.Observation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("elevated 503 rate", result.Observation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SampleHealthReportsDegradedWhenTheSampleServiceReportsDegraded()
    {
        var handler = new RouteHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/status" => Json(HttpStatusCode.OK, StatusBody("degraded",
                "Simulated elevated latency during a traffic burst (demo only).")),
            "/readyz" => Json(HttpStatusCode.OK, """{"ready":true,"service":"payments-api"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var probe = CreateProbe(handler, new StubDeployments(ReadyDeployment));

        var health = await probe.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(health);
        Assert.Equal("degraded", health!.Status);
        Assert.Contains("Simulated elevated latency", health.Summary);
        Assert.Contains("deployment payments-api", string.Join(", ",
            health.Dependencies!.Select(dependency => dependency.Name)));
    }

    [Fact]
    public async Task SampleHealthDoesNotConfirmRecoveryUntilDeploymentReplicasAreReady()
    {
        var deployment = new DeploymentInfo(
            "payments-api", "knowledge-agent-demo/payments-api:1.0.0", 3, 2, "Progressing", Now);
        var handler = new RouteHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/status" => Json(HttpStatusCode.OK, StatusBody("healthy", "Sample service is healthy.")),
            "/readyz" => Json(HttpStatusCode.OK, """{"ready":true,"service":"payments-api"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var recovering = CreateProbe(handler, new StubDeployments(deployment));

        var recoveringHealth = await recovering.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(recoveringHealth);
        Assert.Equal("degraded", recoveringHealth!.Status);
        Assert.Contains("recovery is not confirmed", recoveringHealth.Summary);
        Assert.Contains("2/3 ready", recoveringHealth.Summary);
        Assert.Contains(recoveringHealth.Dependencies!, dependency =>
            dependency.Name == "deployment payments-api" && dependency.Status == "Progressing");

        var healthy = CreateProbe(handler, new StubDeployments(ReadyDeployment));
        var recoveredHealth = await healthy.ProbeAsync("tenant-a", "payments-api", default);
        Assert.NotNull(recoveredHealth);
        Assert.Equal("healthy", recoveredHealth!.Status);
        Assert.DoesNotContain("recovery is not confirmed", recoveredHealth.Summary);
    }

    [Fact]
    public async Task SampleHealthMarksAnOldLiveReadingAsStale()
    {
        var handler = new RouteHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/status" => Json(HttpStatusCode.OK, StatusBody("healthy", "Sample service is healthy.",
                observedAt: "2026-12-30T09:55:00Z")),
            "/readyz" => Json(HttpStatusCode.OK, """{"ready":true,"service":"payments-api"}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var probe = CreateProbe(handler, new StubDeployments(ReadyDeployment));

        var health = await probe.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(health);
        Assert.True(health!.Stale);
        Assert.Equal(DateTimeOffset.Parse("2026-12-30T09:55:00Z"), health.UpdatedAt);
        var tool = new GetServiceHealthTool(new StubServiceStore(null), probe);
        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.Contains("stale", result.Observation);
        Assert.Contains("updated 2026-12-30 09:55:00Z", result.Observation);
    }

    [Fact]
    public async Task SampleHealthReportsUnavailableWithoutSilentlyUsingTheCatalog()
    {
        var catalog = new ServiceHealth("tenant-a", "payments-api", "degraded",
            "Seeded catalog says elevated 503 rate.", Now.AddHours(-1));
        var failing = new RouteHandler(_ => throw new HttpRequestException("connection refused"));
        var probe = CreateProbe(failing, new StubDeployments(ReadyDeployment));

        var health = await probe.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(health);
        Assert.Equal("unavailable", health!.Status);
        Assert.Contains("live sample service", health.Source, StringComparison.OrdinalIgnoreCase);
        var tool = new GetServiceHealthTool(new StubServiceStore(catalog), probe);
        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.Contains("payments-api: unavailable", result.Observation);
        Assert.Contains("Live sample service is unavailable", result.Observation);
        Assert.DoesNotContain("catalog fallback", result.Observation);
        Assert.DoesNotContain("elevated 503 rate", result.Observation, StringComparison.OrdinalIgnoreCase);

        // A failed readiness check is also unavailable even if /status itself answered healthy.
        var notReady = new RouteHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/status" => Json(HttpStatusCode.OK, StatusBody("healthy", "Sample service is healthy.")),
            "/readyz" => Json(HttpStatusCode.ServiceUnavailable, """{"ready":false}"""),
            _ => new HttpResponseMessage(HttpStatusCode.NotFound)
        });
        var notReadyHealth = await CreateProbe(notReady, new StubDeployments(ReadyDeployment))
            .ProbeAsync("tenant-a", "payments-api", default);
        Assert.NotNull(notReadyHealth);
        Assert.Equal("unavailable", notReadyHealth!.Status);
        Assert.Contains("Readiness check /readyz returned 503", notReadyHealth.Summary);
    }

    [Fact]
    public async Task CatalogFallbackIsLabelledWhenNoLiveProbeIsConfigured()
    {
        var catalog = new ServiceHealth("tenant-a", "payments-api", "degraded",
            "Seeded catalog says elevated 503 rate.", Now.AddHours(-1));
        var probe = new DisabledProbe();

        var result = await new GetServiceHealthTool(new StubServiceStore(catalog), probe).InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("payments-api: degraded", result.Observation);
        Assert.Contains("catalog", result.Observation);
        Assert.DoesNotContain("live sample service", result.Observation, StringComparison.OrdinalIgnoreCase);
    }

    private static HttpServiceHealthProbe CreateProbe(HttpMessageHandler handler, IDeploymentReader deployments)
    {
        var integrationOptions = new IntegrationOptions
        {
            Health = new HealthProbeOptions
            {
                Enabled = true,
                BaseUrl = "http://sample.test/",
                TimeoutSeconds = 5,
                StatusPath = "/status",
                ReadyPath = "/readyz",
                StaleAfterSeconds = 30
            }
        };
        return new HttpServiceHealthProbe(new StubFactory(handler), Options.Create(integrationOptions),
            new FixedTimeProvider(Now), NullLogger<HttpServiceHealthProbe>.Instance, deployments);
    }

    private static string StatusBody(
        string status, string summary, string observedAt = "2026-12-30T09:59:55Z") =>
        JsonSerializer.Serialize(new
        {
            service = "payments-api",
            status,
            summary,
            version = "1.0.0",
            replica = "payments-api-pod-1",
            observedAt
        });

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed class RouteHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubDeployments(DeploymentInfo deployment) : IDeploymentReader
    {
        public bool Enabled => true;
        public Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(
            string tenantId, string? service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeploymentInfo>?>([deployment]);
    }

    private sealed class DisabledProbe : IServiceHealthProbe
    {
        public bool Enabled => false;
        public Task<ServiceHealth?> ProbeAsync(string tenantId, string service, CancellationToken ct) =>
            Task.FromResult<ServiceHealth?>(null);
    }

    private sealed class StubServiceStore(ServiceHealth? health) : IServiceHealthStore
    {
        public Task<IReadOnlyList<ServiceHealth>> ListAsync(string tenantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ServiceHealth>>(health is null ? [] : [health]);

        public Task<ServiceHealth?> GetAsync(string tenantId, string name, CancellationToken ct) =>
            Task.FromResult(health is not null &&
                            string.Equals(health.Name, name, StringComparison.OrdinalIgnoreCase)
                ? health
                : null);

        public Task UpsertAsync(ServiceHealth health, CancellationToken ct) => Task.CompletedTask;
        public Task RecordRestartAsync(string tenantId, string name, DateTimeOffset at, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
