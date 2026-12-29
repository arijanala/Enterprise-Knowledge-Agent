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

public sealed class IntegrationTests
{
    private static readonly ToolInvocationContext Context = new(
        "tenant-a", "alice",
        new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string>(), false),
        Guid.NewGuid());

    [Fact]
    public async Task JiraPublisherPostsAnIssueAndReturnsItsKey()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, """{"key":"OPS-42"}"""));
        var publisher = new JiraTicketPublisher(new StubFactory(handler),
            Options.Create(Settings(new JiraOptions
            {
                Enabled = true,
                BaseUrl = "https://example.atlassian.net/",
                ProjectKey = "OPS",
                UserEmail = "bot@example.com",
                ApiToken = "token"
            })), NullLogger<JiraTicketPublisher>.Instance);

        var result = await publisher.PublishAsync(Ticket(), default);

        Assert.True(result.Succeeded);
        Assert.Equal("OPS-42", result.Reference);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://example.atlassian.net/rest/api/2/issue", request.Uri.ToString());
        Assert.Equal("Basic", request.Authorization!.Scheme);
        var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("OPS", body.RootElement.GetProperty("fields").GetProperty("project").GetProperty("key").GetString());
    }

    [Fact]
    public async Task WebhookPublisherPostsTheTicketEvent()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var publisher = new WebhookTicketPublisher(new StubFactory(handler),
            Options.Create(Settings(webhook: new TicketWebhookOptions { Enabled = true, Url = "https://hooks.example.com/t", Token = "abc" })),
            NullLogger<WebhookTicketPublisher>.Instance);

        var result = await publisher.PublishAsync(Ticket(), default);

        Assert.True(result.Succeeded);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer", request.Authorization!.Scheme);
        var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("INC-1", body.RootElement.GetProperty("reference").GetString());
    }

    [Fact]
    public async Task ExternalToolSubstitutesParametersAndRejectsAHostOutsideTheAllowList()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"degraded"}""")
        });
        var tool = new ConfigurableHttpTool(StatusTool("status.example.com"),
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);

        var result = await tool.InvokeAsync(new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("degraded", result.Observation);
        Assert.Equal("https://status.example.com/api/payments-api", Assert.Single(handler.Requests).Uri.ToString());

        var denied = new ConfigurableHttpTool(StatusTool("other.example.com"),
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);
        var deniedResult = await denied.InvokeAsync(new Dictionary<string, string> { ["service"] = "x" }, Context, default);
        Assert.False(deniedResult.Succeeded);
        Assert.Contains("allow-list", deniedResult.Observation);
    }

    [Fact]
    public async Task KubernetesReaderListsDeploymentsAndFiltersToTheService()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, KubernetesDeploymentList()));
        var reader = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var listed = await reader.ListRecentAsync("tenant-a", "payments-api", default);

        var deployment = Assert.Single(listed!);
        Assert.Equal("payments-api", deployment.Name);
        Assert.Equal("registry.example.com/payments-api:1.4.2", deployment.Image);
        Assert.Equal(3, deployment.DesiredReplicas);
        Assert.Equal(2, deployment.ReadyReplicas);
        Assert.Equal("Progressing", deployment.Status);
        Assert.Equal(DateTimeOffset.Parse("2026-12-28T09:00:00Z"), deployment.UpdatedAt);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://k8s.example.com/apis/apps/v1/namespaces/ops/deployments", request.Uri.ToString());
        Assert.Equal("Bearer", request.Authorization!.Scheme);
        Assert.Equal("k8s-token", request.Authorization.Parameter);
    }

    [Fact]
    public async Task KubernetesScalerPatchesTheScaleSubresourceAndEnforcesTheReplicaBound()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"kind":"Scale","spec":{"replicas":4}}"""));
        var scaler = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var result = await scaler.ScaleAsync("tenant-a", "payments-api", 4, default);

        Assert.True(result.Succeeded);
        Assert.Contains("4 replica(s)", result.Message);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("https://k8s.example.com/apis/apps/v1/namespaces/ops/deployments/payments-api/scale",
            request.Uri.ToString());
        Assert.Equal("application/merge-patch+json", request.ContentType);
        var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(4, body.RootElement.GetProperty("spec").GetProperty("replicas").GetInt32());

        Assert.False((await scaler.ScaleAsync("tenant-a", "payments-api", 0, default)).Succeeded);
        Assert.False((await scaler.ScaleAsync("tenant-a", "payments-api", 11, default)).Succeeded);
        Assert.False((await scaler.ScaleAsync("tenant-a", "payments/../x", 2, default)).Succeeded);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task KubernetesIntegrationIsDisabledByDefaultAndFailsClosed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, KubernetesDeploymentList()));
        var reader = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings()), TimeProvider.System, NullLogger<KubernetesWorkloadClient>.Instance);

        Assert.False(reader.Enabled);
        Assert.Null(await reader.ListRecentAsync("tenant-a", "payments-api", default));
        Assert.False((await reader.ScaleAsync("tenant-a", "payments-api", 2, default)).Succeeded);

        var deployments = new GetRecentDeploymentsTool(reader);
        var listed = await deployments.InvokeAsync(new Dictionary<string, string>(), Context, default);
        Assert.False(listed.Succeeded);
        Assert.Contains("not enabled", listed.Observation);

        var scale = new ScaleDeploymentTool(reader);
        var scaled = await scale.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["replicas"] = "2"
        }, Context, default);
        Assert.False(scaled.Succeeded);
        Assert.Empty(handler.Requests);
        Assert.True(scale.Descriptor.RequiresApproval);
        Assert.True(scale.Descriptor.Reversible);
    }

    [Fact]
    public async Task KubernetesToolsFormatDeploymentsAndValidateScaleArguments()
    {
        var handler = new RecordingHandler(request =>
            request.Method == HttpMethod.Get
                ? Json(HttpStatusCode.OK, KubernetesDeploymentList())
                : Json(HttpStatusCode.OK, """{"spec":{"replicas":2}}"""));
        var client = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var deployments = await new GetRecentDeploymentsTool(client).InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.True(deployments.Succeeded);
        Assert.Contains("payments-api: Progressing (2/3 ready)", deployments.Observation);
        Assert.Contains("payments-api:1.4.2", deployments.Observation);

        var scale = new ScaleDeploymentTool(client);
        var invalid = await scale.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["replicas"] = "many"
        }, Context, default);
        Assert.False(invalid.Succeeded);
        Assert.Contains("whole number", invalid.Observation);
        Assert.Single(handler.Requests);

        var scaled = await scale.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["replicas"] = "2"
        }, Context, default);
        Assert.True(scaled.Succeeded);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task LogReaderReadsBoundedLinesAndFailsClosed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"lines":["a","b","c","d"]}"""));
        var reader = new HttpLogReader(new StubFactory(handler),
            Options.Create(Settings(logs: new LogsOptions
            {
                Enabled = true,
                BaseUrl = "https://logs.example.com/",
                TimeoutSeconds = 5,
                MaxLines = 3
            })), NullLogger<HttpLogReader>.Instance);

        var lines = await reader.ReadRecentAsync("tenant-a", "payments-api", default);

        Assert.NotNull(lines);
        Assert.Equal(["a", "b", "c"], lines);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://logs.example.com/payments-api", request.Uri.ToString());
        Assert.Null(request.Authorization);

        var disabled = new HttpLogReader(new StubFactory(handler),
            Options.Create(Settings()), NullLogger<HttpLogReader>.Instance);
        Assert.False(disabled.Enabled);
        Assert.Null(await disabled.ReadRecentAsync("tenant-a", "payments-api", default));
        Assert.Single(handler.Requests);

        var failing = new HttpLogReader(
            new StubFactory(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            Options.Create(Settings(logs: new LogsOptions { Enabled = true, BaseUrl = "https://logs.example.com/" })),
            NullLogger<HttpLogReader>.Instance);
        Assert.Null(await failing.ReadRecentAsync("tenant-a", "payments-api", default));

        var malformed = new HttpLogReader(
            new StubFactory(new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"other":[]}"""))),
            Options.Create(Settings(logs: new LogsOptions { Enabled = true, BaseUrl = "https://logs.example.com/" })),
            NullLogger<HttpLogReader>.Instance);
        Assert.Null(await malformed.ReadRecentAsync("tenant-a", "payments-api", default));
    }

    [Fact]
    public async Task HealthProbeReadsOptionalDependenciesIntoServiceHealth()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            """{"status":"degraded","summary":"503 rate elevated","dependencies":[{"name":"db","status":"healthy"},{"name":"cache","status":"degraded","summary":"high miss rate"}]}"""));
        var probe = new HttpServiceHealthProbe(new StubFactory(handler),
            Options.Create(Settings(health: new HealthProbeOptions
            {
                Enabled = true,
                BaseUrl = "https://health.example.com/",
                TimeoutSeconds = 5
            })),
            TimeProvider.System, NullLogger<HttpServiceHealthProbe>.Instance);

        var health = await probe.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(health);
        Assert.NotNull(health!.Dependencies);
        Assert.Equal(2, health.Dependencies!.Count);
        Assert.Equal(new ServiceDependency("db", "healthy"), health.Dependencies[0]);
        Assert.Equal("high miss rate", health.Dependencies[1].Summary);

        var tool = new GetServiceHealthTool(new StubServiceStore(null), probe);
        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.True(result.Succeeded);
        Assert.Contains("dependencies: db healthy, cache degraded", result.Observation);
    }

    [Fact]
    public async Task IncidentContextToolCombinesHealthTicketsDeploymentsAndLogs()
    {
        var now = DateTimeOffset.Parse("2026-12-28T09:30:00Z");
        var health = new ServiceHealth("tenant-a", "payments-api", "degraded", "Elevated 503 rate.",
            now, now.AddMinutes(-5),
            [new ServiceDependency("db", "healthy"), new ServiceDependency("cache", "degraded", "high miss rate")]);
        var ticket = new IncidentTicket(Guid.NewGuid(), "tenant-a", "INC-0001", "payments-api", "SEV-2",
            "503s on checkout", "open", "alice", now);
        var tool = new GetIncidentContextTool(
            new StubServiceStore(health),
            new StubProbe(enabled: false),
            new StubTicketStore([ticket]),
            new StubDeployments(true, [new DeploymentInfo("payments-api", "payments:1.4.2", 3, 2, "Progressing", now)]),
            new StubLogs(true, ["2026-12-28T09:20:00Z ERROR 503 checkout", "2026-12-28T09:19:00Z WARN retry"]));

        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.False(tool.Descriptor.RequiresApproval);
        Assert.Contains("Health: payments-api: degraded", result.Observation);
        Assert.Contains("Dependencies: db healthy, cache degraded (high miss rate)", result.Observation);
        Assert.Contains("INC-0001 [SEV-2] open: 503s on checkout", result.Observation);
        Assert.Contains("payments-api: Progressing (2/3 ready), image payments:1.4.2", result.Observation);
        Assert.Contains("ERROR 503 checkout", result.Observation);

        var offline = new GetIncidentContextTool(
            new StubServiceStore(health), new StubProbe(false), new StubTicketStore(),
            new StubDeployments(false), new StubLogs(false));
        var offlineResult = await offline.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.True(offlineResult.Succeeded);
        Assert.Contains("Kubernetes lookup is not enabled", offlineResult.Observation);
        Assert.Contains("log collection is not enabled", offlineResult.Observation);

        var unavailable = new GetIncidentContextTool(
            new StubServiceStore(health), new StubProbe(false), new StubTicketStore(),
            new StubDeployments(true), new StubLogs(true));
        var unavailableResult = await unavailable.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.Contains("Recent deployments: unavailable.", unavailableResult.Observation);
        Assert.Contains("Recent logs: unavailable.", unavailableResult.Observation);

        var missing = await tool.InvokeAsync(new Dictionary<string, string>(), Context, default);
        Assert.False(missing.Succeeded);
    }

    [Fact]
    public async Task TicketToolMirrorsTheLocalTicketIntoTheTracker()
    {
        var published = new RecordingPublisher();
        var tool = new CreateIncidentTicketTool(new StubTicketStore(), [published], TimeProvider.System);

        var result = await tool.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["summary"] = "503s for a subset of merchants",
            ["severity"] = "SEV-2"
        }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("Opened INC-1", result.Observation);
        Assert.Contains("jira OPS-42", result.Observation);
        Assert.Single(published.Tickets);
    }

    private static ExternalToolOptions StatusTool(string allowedHost) => new()
    {
        Name = "status_lookup",
        Description = "Reads an external status page.",
        UrlTemplate = "https://status.example.com/api/{service}",
        Parameters = ["service"],
        AllowedHosts = [allowedHost]
    };

    private static IncidentTicket Ticket() => new(
        Guid.NewGuid(), "tenant-a", "INC-1", "payments-api", "SEV-2",
        "503s for a subset of merchants", "Open", "alice", DateTimeOffset.UtcNow);

    private static IntegrationOptions Settings(
        JiraOptions? jira = null, TicketWebhookOptions? webhook = null, KubernetesOptions? kubernetes = null,
        LogsOptions? logs = null, HealthProbeOptions? health = null) => new()
    {
        Jira = jira ?? new JiraOptions(),
        TicketWebhook = webhook ?? new TicketWebhookOptions(),
        Health = health ?? new HealthProbeOptions(),
        Logs = logs ?? new LogsOptions(),
        Kubernetes = kubernetes ?? new KubernetesOptions()
    };

    private static KubernetesOptions KubernetesOptions() => new()
    {
        Enabled = true,
        BaseUrl = "https://k8s.example.com/",
        Namespace = "ops",
        Token = "k8s-token",
        TimeoutSeconds = 5,
        MaxReplicas = 10,
        MaxDeployments = 20
    };

    private static string KubernetesDeploymentList() => """
        {
          "items": [
            {
              "metadata": { "name": "payments-api", "creationTimestamp": "2026-12-20T10:00:00Z" },
              "spec": {
                "replicas": 3,
                "template": { "spec": { "containers": [
                  { "name": "api", "image": "registry.example.com/payments-api:1.4.2" } ] } }
              },
              "status": {
                "readyReplicas": 2,
                "conditions": [ { "type": "Progressing", "lastUpdateTime": "2026-12-28T09:00:00Z" } ]
              }
            },
            {
              "metadata": { "name": "search-api", "creationTimestamp": "2026-12-01T10:00:00Z" },
              "spec": {
                "replicas": 2,
                "template": { "spec": { "containers": [ { "image": "search:1.0" } ] } }
              },
              "status": { "readyReplicas": 2 }
            }
          ]
        }
        """;

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed record RecordedRequest(
        HttpMethod Method, Uri Uri, System.Net.Http.Headers.AuthenticationHeaderValue? Authorization,
        string? Body, string? ContentType);

    /// <summary>Captures the request before the caller disposes it, including its JSON body.</summary>
    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var contentType = request.Content?.Headers.ContentType?.MediaType;
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization, body, contentType));
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class RecordingPublisher : ITicketPublisher
    {
        public string Name => "jira";
        public bool Enabled => true;
        public List<IncidentTicket> Tickets { get; } = [];

        public Task<TicketPublishResult> PublishAsync(IncidentTicket ticket, CancellationToken ct)
        {
            Tickets.Add(ticket);
            return Task.FromResult(TicketPublishResult.Delivered("OPS-42"));
        }
    }

    private sealed class StubTicketStore(IReadOnlyList<IncidentTicket>? tickets = null) : IIncidentTicketStore
    {
        public Task<IReadOnlyList<IncidentTicket>> ListAsync(
            string tenantId, string? service, string? status, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IncidentTicket>>(tickets ?? []);

        public Task<IncidentTicket> CreateAsync(
            string tenantId, string service, string severity, string summary, string createdBy,
            DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult(new IncidentTicket(Guid.NewGuid(), tenantId, "INC-1", service, severity,
                summary, "Open", createdBy, now));

        public Task<IncidentTicket?> ResolveAsync(
            Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IncidentTicket?>(null);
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

    private sealed class StubProbe(bool enabled, ServiceHealth? live = null) : IServiceHealthProbe
    {
        public bool Enabled => enabled;
        public Task<ServiceHealth?> ProbeAsync(string tenantId, string service, CancellationToken ct) =>
            Task.FromResult(live);
    }

    private sealed class StubDeployments(bool enabled, IReadOnlyList<DeploymentInfo>? items = null) : IDeploymentReader
    {
        public bool Enabled => enabled;
        public Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(
            string tenantId, string? service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeploymentInfo>?>(enabled ? items : null);
    }

    private sealed class StubLogs(bool enabled, IReadOnlyList<string>? lines = null) : ILogReader
    {
        public bool Enabled => enabled;
        public Task<IReadOnlyList<string>?> ReadRecentAsync(
            string tenantId, string service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(enabled ? lines : null);
    }
}
