using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.TestSupport;

namespace KnowledgeAgent.SecurityTests;

/// <summary>
/// Covers the incident endpoint source/status contract: local tickets when ticketing is disabled,
/// external tickets when it is enabled, an explicit unavailable state without local fallback, and
/// the real approval path writing to a local ticketing HTTP service.
/// </summary>
public sealed class IncidentsSourceApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task TicketingDisabledShowsLocalTicketsAndKeepsTenantAndAuthBoundaries()
    {
        using var factory = new TestWebApplicationFactory();
        var now = DateTimeOffset.UtcNow;
        await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2", "local tenant A", "alice", now, default);
        await factory.Tickets.CreateAsync("tenant-b", "payments-api", "SEV-1", "local tenant B", "alice", now, default);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/incidents")).StatusCode);

        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var list = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=open", Json);

        Assert.NotNull(list);
        Assert.Equal("local", list!.Source);
        Assert.Equal("ok", list.Status);
        Assert.Null(list.Message);
        var ticket = Assert.Single(list.Tickets);
        Assert.Equal("local", ticket.Source);
        Assert.Equal("local tenant A", ticket.Summary);
        Assert.NotNull(ticket.Id);
        Assert.Equal("alice", ticket.CreatedBy);
        Assert.True(ticket.CanResolve);

        // Resolve stays administrator-only and tenant-scoped.
        var forbidden = await alice.PostAsync($"/api/admin/incidents/{ticket.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var otherTenantAdmin = factory.Client("admin", "tenant-b", "administrator");
        var foreign = await otherTenantAdmin.PostAsync($"/api/admin/incidents/{ticket.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task TicketingEnabledShowsExternalTicketsOnlyAndResolvesNothingExternally()
    {
        var now = DateTimeOffset.UtcNow;
        var reader = new ScriptedTicketReader
        {
            Enabled = true,
            Respond = (tenant, _) => tenant == "tenant-a"
                ? [new TicketSummary("OPS-42", "payments-api", "SEV-2", "open", "External checkout 503s", now)]
                : [new TicketSummary("OPS-99", "payments-api", "SEV-1", "open", "Tenant B external", now)]
        };
        using var factory = new TestWebApplicationFactory(ticketReader: reader);
        await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2", "local must not appear", "alice", now, default);

        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var list = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?service=payments-api", Json);

        Assert.NotNull(list);
        Assert.Equal("external", list!.Source);
        Assert.Equal("ok", list.Status);
        Assert.Null(list.Message);
        var ticket = Assert.Single(list.Tickets);
        Assert.Equal("external", ticket.Source);
        Assert.Equal("OPS-42", ticket.Reference);
        Assert.Equal("External checkout 503s", ticket.Summary);
        Assert.Null(ticket.Id);
        Assert.Null(ticket.CreatedBy);
        Assert.False(ticket.CanResolve);
        Assert.Equal("tenant-a", reader.LastTenantId);
        Assert.Equal("payments-api", reader.LastService);

        using var bob = factory.Client("bob", "tenant-b", "employee", "engineering");
        var other = await bob.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=open", Json);
        Assert.Equal("OPS-99", Assert.Single(other!.Tickets).Reference);
        Assert.Equal("tenant-b", reader.LastTenantId);

        // The external adapter has no resolved history or resolve action; never fall back to local.
        var resolved = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=resolved", Json);
        Assert.Equal("external", resolved!.Source);
        Assert.Equal("unsupported", resolved.Status);
        Assert.Empty(resolved.Tickets);
        Assert.False(string.IsNullOrWhiteSpace(resolved.Message));

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/incidents")).StatusCode);
    }

    [Fact]
    public async Task EnabledTicketingThatIsUnavailableShowsNoLocalFallback()
    {
        var reader = new ScriptedTicketReader { Enabled = true, Respond = (_, _) => null };
        using var factory = new TestWebApplicationFactory(ticketReader: reader);
        await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2",
            "local ticket must not be shown", "alice", DateTimeOffset.UtcNow, default);

        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var list = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents", Json);

        Assert.NotNull(list);
        Assert.Equal("external", list!.Source);
        Assert.Equal("unavailable", list.Status);
        Assert.Empty(list.Tickets);
        Assert.Contains("unavailable", list.Message!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("local ticket must not be shown", JsonSerializer.Serialize(list), StringComparison.Ordinal);
        Assert.DoesNotContain("exception", list.Message!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExternalEmptyResultIsOkAndEmptyNotUnavailable()
    {
        var reader = new ScriptedTicketReader { Enabled = true, Respond = (_, _) => [] };
        using var factory = new TestWebApplicationFactory(ticketReader: reader);

        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var list = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=open", Json);

        Assert.NotNull(list);
        Assert.Equal("external", list!.Source);
        Assert.Equal("ok", list.Status);
        Assert.Null(list.Message);
        Assert.Empty(list.Tickets);
    }

    [Fact]
    public async Task EnabledTicketingReadsExternalTicketsFromTheLocalHttpService()
    {
        await using var server = await LocalIntegrationServer.StartAsync(server =>
        {
            server.Tickets.Add(new TicketPayload("OPS-42", "payments-api", "SEV-2", "open",
                "Checkout 503s in tracker", "2026-12-28T09:00:00Z"));
        });
        using var factory = new TestWebApplicationFactory(settings: TicketingSettings(server.BaseUrl));

        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var list = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=open", Json);

        Assert.NotNull(list);
        Assert.Equal("external", list!.Source);
        Assert.Equal("ok", list.Status);
        var ticket = Assert.Single(list.Tickets);
        Assert.Equal("OPS-42", ticket.Reference);
        Assert.Null(ticket.Id);
        Assert.False(ticket.CanResolve);
        Assert.Equal("external", ticket.Source);
        var call = Assert.Single(server.Calls);
        Assert.Equal("GET", call.Method);
        Assert.Equal("/tickets?status=open", call.PathAndQuery);
    }

    [Fact]
    public async Task ApprovedTicketCreationPostsToTheLocalHttpServiceAndCreatesNoLocalTicket()
    {
        await using var server = await LocalIntegrationServer.StartAsync(server => server.CreateReference = "OPS-77");
        using var factory = new TestWebApplicationFactory(settings: TicketingSettings(server.BaseUrl));
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"open a ticket","action":"tool","tool":"create_incident_ticket","arguments":{"service":"payments-api","summary":"Elevated 503 rate","severity":"SEV-2"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"Ticket recorded."}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");

        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "open a ticket for payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal("WaitingForApproval", waiting!.Status);
        Assert.DoesNotContain(server.Calls, call => call.Method == "POST");

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var approval = Assert.Single((await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!);
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var run = await decided.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("Completed", run!.Status);

        var post = Assert.Single(server.Calls, call => call.Method == "POST");
        Assert.Equal("/tickets", post.PathAndQuery);
        var body = JsonDocument.Parse(post.Body!);
        Assert.Equal("payments-api", body.RootElement.GetProperty("service").GetString());
        Assert.Equal("SEV-2", body.RootElement.GetProperty("severity").GetString());
        Assert.Equal("Elevated 503 rate", body.RootElement.GetProperty("summary").GetString());
        Assert.Equal("alice", body.RootElement.GetProperty("requestedBy").GetString());
        Assert.Equal("tenant-a", body.RootElement.GetProperty("tenant").GetString());

        var local = await factory.Tickets.ListAsync("tenant-a", null, "open", 100, default);
        Assert.Empty(local);
    }

    private static Dictionary<string, string?> TicketingSettings(string baseUrl) => new()
    {
        ["Integrations:Ticketing:Enabled"] = "true",
        ["Integrations:Ticketing:BaseUrl"] = baseUrl,
        ["Integrations:Ticketing:TimeoutSeconds"] = "3"
    };

    private sealed class ScriptedTicketReader : ITicketReader
    {
        public bool Enabled { get; set; }
        public string? LastTenantId { get; private set; }
        public string? LastService { get; private set; }
        public Func<string, string?, IReadOnlyList<TicketSummary>?> Respond { get; set; } = (_, _) => [];

        public Task<IReadOnlyList<TicketSummary>?> ListOpenAsync(
            string tenantId, string? service, CancellationToken ct)
        {
            LastTenantId = tenantId;
            LastService = service;
            return Task.FromResult(Respond(tenantId, service));
        }
    }

    private sealed record IncidentListDto(
        string Source, string Status, string? Message, List<IncidentDto> Tickets);

    private sealed record IncidentDto(
        string Source, Guid? Id, string Reference, string Service, string Severity, string Summary,
        string Status, string? CreatedBy, DateTimeOffset? CreatedAt, string? ResolvedBy,
        DateTimeOffset? ResolvedAt, bool CanResolve);

    private sealed record RunDto(Guid Id, string Status);

    private sealed record ApprovalDto(Guid Id, Guid RunId, string ToolName);
}
