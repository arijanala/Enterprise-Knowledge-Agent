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

    private static IntegrationOptions Settings(JiraOptions? jira = null, TicketWebhookOptions? webhook = null) => new()
    {
        Jira = jira ?? new JiraOptions(),
        TicketWebhook = webhook ?? new TicketWebhookOptions()
    };

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed record RecordedRequest(
        HttpMethod Method, Uri Uri, System.Net.Http.Headers.AuthenticationHeaderValue? Authorization, string? Body);

    /// <summary>Captures the request before the caller disposes it, including its JSON body.</summary>
    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization, body));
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

    private sealed class StubTicketStore : IIncidentTicketStore
    {
        public Task<IReadOnlyList<IncidentTicket>> ListAsync(
            string tenantId, string? service, string? status, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IncidentTicket>>([]);

        public Task<IncidentTicket> CreateAsync(
            string tenantId, string service, string severity, string summary, string createdBy,
            DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult(new IncidentTicket(Guid.NewGuid(), tenantId, "INC-1", service, severity,
                summary, "Open", createdBy, now));

        public Task<IncidentTicket?> ResolveAsync(
            Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IncidentTicket?>(null);
    }
}
