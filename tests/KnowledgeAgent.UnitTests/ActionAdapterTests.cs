using System.Net;
using System.Text;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure.Integrations;
using KnowledgeAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class ActionAdapterTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string> { "employee" }, false);

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    [InlineData(HttpStatusCode.RequestTimeout, true)]
    [InlineData(HttpStatusCode.Conflict, false)]
    [InlineData(HttpStatusCode.Forbidden, false)]
    public async Task KubernetesScaleClassifiesServerAndTimeoutFailuresAsUnknown(HttpStatusCode status, bool expectedUnknown)
    {
        var handler = new StubHandler((_, _) => Task.FromResult(Json(status, "{}")));
        var client = KubernetesClient(handler);

        var result = await client.ScaleAsync("tenant-a", "payments-api", 3, default);

        Assert.False(result.Succeeded);
        Assert.Equal(expectedUnknown, result.OutcomeUnknown);
        if (expectedUnknown)
            Assert.Contains("unknown", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KubernetesScaleClassifiesConnectionLossAndTimeoutAsUnknown()
    {
        var connection = KubernetesClient(new StubHandler((_, _) =>
            throw new HttpRequestException("connection reset after request was sent")));
        var lost = await connection.ScaleAsync("tenant-a", "payments-api", 3, default);
        Assert.False(lost.Succeeded);
        Assert.True(lost.OutcomeUnknown);
        Assert.Contains("unknown", lost.Message, StringComparison.OrdinalIgnoreCase);

        var timeout = KubernetesClient(new StubHandler((_, _) =>
            throw new TaskCanceledException("request timed out")));
        var timedOut = await timeout.ScaleAsync("tenant-a", "payments-api", 3, default);
        Assert.False(timedOut.Succeeded);
        Assert.True(timedOut.OutcomeUnknown);
        Assert.Contains("unknown", timedOut.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ScaleToolMapsUnknownAndReconcilesReadOnlyWithoutCallingScalerAgain()
    {
        var scaler = new FakeScaler(DeploymentScaleResult.Unknown("The Kubernetes API returned 503 after dispatch."));
        var deployments = new FakeDeployments(new DeploymentInfo(
            "payments-api", "image", DesiredReplicas: 3, ReadyReplicas: 2, "Progressing", null));
        var tool = new ScaleDeploymentTool(scaler, deployments, new FixedTimeProvider(DateTimeOffset.UnixEpoch));
        var arguments = new Dictionary<string, string> { ["service"] = "payments-api", ["replicas"] = "3" };
        var context = new ToolInvocationContext("tenant-a", "alice", Scope, Guid.NewGuid(), "op-1");

        var result = await tool.InvokeAsync(arguments, context, default);
        Assert.False(result.Succeeded);
        Assert.True(result.OutcomeUnknown);
        Assert.Equal(1, scaler.Calls);

        var evidence = await tool.ReconcileAsync(arguments, context, default);
        Assert.Equal(1, scaler.Calls); // reconciliation never sends the write again
        Assert.True(evidence.StateObserved);
        Assert.True(evidence.RequestedStateObserved);
        Assert.Equal(3, evidence.DesiredReplicas);
        Assert.Equal(2, evidence.ReadyReplicas);
        Assert.Contains("ready state is distinct", evidence.Summary, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("desired=3", evidence.Summary);
        Assert.Contains("ready=2", evidence.Summary);
        Assert.Equal("Kubernetes deployment read (read-only)", evidence.Source);
        Assert.Equal(DateTimeOffset.UnixEpoch, evidence.ObservedAt);

        // A known rejection stays a known failure, not an unknown outcome.
        var rejectedScaler = new FakeScaler(DeploymentScaleResult.Failed("The Kubernetes API returned 409."));
        var rejected = await new ScaleDeploymentTool(rejectedScaler).InvokeAsync(arguments, context, default);
        Assert.False(rejected.Succeeded);
        Assert.False(rejected.OutcomeUnknown);
    }

    [Fact]
    public async Task TicketCreateSendsStableIdempotencyKeyWhenConfiguredAndClassifiesAmbiguity()
    {
        var responses = new Queue<HttpResponseMessage>([
            Json(HttpStatusCode.Created, """{"reference":"OPS-9"}"""),
            Json(HttpStatusCode.InternalServerError, "{}"),
            Json(HttpStatusCode.BadRequest, "{}"),
            Json(HttpStatusCode.Created, "{}"),
            new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("not-json", Encoding.UTF8, "application/json")
            }
        ]);
        var handler = new StubHandler((_, _) => Task.FromResult(responses.Dequeue()));
        var client = TicketClient(handler, idempotencyHeader: "Idempotency-Key");

        var created = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-123");
        Assert.True(created.Succeeded);
        Assert.Equal("OPS-9", created.Reference);
        Assert.Equal("op-stable-123", Assert.Single(handler.IdempotencyKeys));

        var serverFailure = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-123");
        Assert.False(serverFailure.Succeeded);
        Assert.True(serverFailure.OutcomeUnknown);
        Assert.Contains("unknown", serverFailure.Message, StringComparison.OrdinalIgnoreCase);

        var rejected = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-124");
        Assert.False(rejected.Succeeded);
        Assert.False(rejected.OutcomeUnknown);
        Assert.Contains("rejected", rejected.Message, StringComparison.OrdinalIgnoreCase);

        var noReference = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-125");
        Assert.False(noReference.Succeeded);
        Assert.True(noReference.OutcomeUnknown);

        var malformed = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-126");
        Assert.False(malformed.Succeeded);
        Assert.True(malformed.OutcomeUnknown);
    }

    [Fact]
    public async Task TicketCreateSendsNoIdempotencyHeaderWhenTheServiceDoesNotSupportOne()
    {
        var responses = new Queue<HttpResponseMessage>([
            Json(HttpStatusCode.Created, """{"reference":"OPS-10"}""")
        ]);
        var handler = new StubHandler((_, _) => Task.FromResult(responses.Dequeue()));
        var client = TicketClient(handler, idempotencyHeader: "");

        var created = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-123");

        Assert.True(created.Succeeded);
        Assert.Empty(handler.IdempotencyKeys);
    }

    [Fact]
    public async Task TicketTimeoutIsUnknownAndDoesNotClaimNoTicketWasCreated()
    {
        var client = TicketClient(new StubHandler((_, _) => throw new TaskCanceledException("timed out")),
            idempotencyHeader: "Idempotency-Key");

        var result = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s",
            "alice", default, "op-stable-123");

        Assert.False(result.Succeeded);
        Assert.True(result.OutcomeUnknown);
        Assert.Contains("unknown", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("may have been created", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TicketToolPassesOperationIdAndMapsUnknownToUnknownToolResult()
    {
        var creator = new FakeTicketCreator(TicketCreateResult.Unknown("Ticket create response was lost after dispatch."));
        var tool = new CreateIncidentTicketTool(
            new UnusedTicketStore(), creator, [], new FixedTimeProvider(DateTimeOffset.UnixEpoch));
        var context = new ToolInvocationContext("tenant-a", "alice", Scope, Guid.NewGuid(), "op-ticket-77");

        var result = await tool.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["summary"] = "Checkout 503s",
            ["severity"] = "SEV-2"
        }, context, default);

        Assert.False(result.Succeeded);
        Assert.True(result.OutcomeUnknown);
        Assert.Equal("op-ticket-77", creator.LastOperationId);
    }

    private static KubernetesWorkloadClient KubernetesClient(HttpMessageHandler handler) =>
        new(new SingleClientFactory(handler), Options.Create(new IntegrationOptions
        {
            Kubernetes = new KubernetesOptions
            {
                Enabled = true,
                BaseUrl = "https://kubernetes.test/",
                Namespace = "demo",
                TimeoutSeconds = 3,
                MaxReplicas = 10
            }
        }), TimeProvider.System, NullLogger<KubernetesWorkloadClient>.Instance);

    private static HttpTicketClient TicketClient(HttpMessageHandler handler, string idempotencyHeader) =>
        new(new SingleClientFactory(handler), Options.Create(new IntegrationOptions
        {
            Ticketing = new TicketingOptions
            {
                Enabled = true,
                BaseUrl = "http://ticket.test/",
                TimeoutSeconds = 3,
                IdempotencyHeader = idempotencyHeader
            }
        }), NullLogger<HttpTicketClient>.Instance);

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond)
        : HttpMessageHandler
    {
        public List<string> IdempotencyKeys { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("Idempotency-Key", out var values))
                IdempotencyKeys.AddRange(values);
            return respond(request, cancellationToken);
        }
    }

    private sealed class FakeScaler(DeploymentScaleResult result) : IDeploymentScaler
    {
        public int Calls { get; private set; }
        public bool Enabled => true;
        public Task<DeploymentScaleResult> ScaleAsync(string tenantId, string service, int replicas, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(result);
        }
    }

    private sealed class FakeDeployments(DeploymentInfo? deployment) : IDeploymentReader
    {
        public bool Enabled => true;
        public Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(
            string tenantId, string? service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeploymentInfo>?>(deployment is null ? null : [deployment]);
    }

    private sealed class FakeTicketCreator(TicketCreateResult result) : ITicketCreator
    {
        public bool Enabled => true;
        public string? LastOperationId { get; private set; }

        public Task<TicketCreateResult> CreateAsync(
            string tenantId, string service, string severity, string summary, string requestedBy,
            CancellationToken ct) => CreateAsync(tenantId, service, severity, summary, requestedBy, ct, null);

        public Task<TicketCreateResult> CreateAsync(
            string tenantId, string service, string severity, string summary, string requestedBy,
            CancellationToken ct, string? operationId)
        {
            LastOperationId = operationId;
            return Task.FromResult(result);
        }
    }

    private sealed class UnusedTicketStore : IIncidentTicketStore
    {
        public Task<IReadOnlyList<IncidentTicket>> ListAsync(
            string tenantId, string? service, string? status, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IncidentTicket>>([]);

        public Task<IncidentTicket> CreateAsync(
            string tenantId, string service, string severity, string summary, string createdBy,
            DateTimeOffset now, CancellationToken ct) => throw new InvalidOperationException("Unused.");

        public Task<IncidentTicket?> ResolveAsync(
            Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IncidentTicket?>(null);
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
