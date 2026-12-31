using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.SecurityTests;

/// <summary>
/// Display identity snapshots for actors on runs, approvals, audit events and incident tickets.
/// The subject id stays authoritative for ownership, four-eyes and tenant checks.
/// </summary>
public sealed class IdentityDisplayTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task RunAndAuditSnapshotDisplayNameAndKeepStableSubjectId()
    {
        using var factory = new TestWebApplicationFactory();
        using var alice = factory.Client("sub-alice", "tenant-a", "employee", "engineering",
            name: "Alice Example", username: "alice");
        using var admin = factory.Client("sub-admin", "tenant-a", "administrator",
            name: "Admin Example", username: "admin");

        var started = await alice.PostAsJsonAsync("/api/agent/runs",
            new { goal = "what should I check for payments-api" });
        var run = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.Equal("sub-alice", run!.CreatedBy);
        Assert.Equal("Alice Example", run.CreatedByDisplayName);

        var audit = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        var eventEntry = Assert.Single(audit!, entry => entry.Action == "agent.run.start");
        Assert.Equal("sub-alice", eventEntry.ActorId);
        Assert.Equal("Alice Example", eventEntry.ActorDisplayName);
    }

    [Fact]
    public async Task ApprovalSnapshotsRequesterAndDeciderWithReadableLabels()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"Restart recorded."}""");
        using var alice = factory.Client("sub-alice", "tenant-a", "employee", "engineering",
            name: "Alice Example", username: "alice");
        using var admin = factory.Client("sub-admin", "tenant-a", "administrator",
            name: "Admin Example", username: "admin");

        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("WaitingForApproval", waiting!.Status);

        var pending = await admin.GetFromJsonAsync<List<ApprovalContextDto>>("/api/agent/approvals", Json);
        var approval = Assert.Single(pending!);
        Assert.Equal("sub-alice", approval.RequestedBy);
        Assert.Equal("Alice Example", approval.RequestedByDisplayName);

        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}",
            new { decision = "approve", comment = "Checked." });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var detail = await alice.GetFromJsonAsync<RunDetailDto>($"/api/agent/runs/{waiting.Id}", Json);
        var recorded = Assert.Single(detail!.Approvals);
        Assert.Equal("sub-alice", recorded.RequestedBy);
        Assert.Equal("Alice Example", recorded.RequestedByDisplayName);
        Assert.Equal("sub-admin", recorded.DecidedBy);
        Assert.Equal("Admin Example", recorded.DecidedByDisplayName);

        var audit = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        var decision = Assert.Single(audit!, entry => entry.Action == "agent.approval.approve");
        Assert.Equal("sub-admin", decision.ActorId);
        Assert.Equal("Admin Example", decision.ActorDisplayName);
    }

    [Fact]
    public async Task UsernameOnlyClaimsAreSnapshottedAsDisplayName()
    {
        using var factory = new TestWebApplicationFactory();
        using var alice = factory.Client("user-123456789", "tenant-a", "employee", "engineering",
            name: null, username: "alice.username");
        using var admin = factory.Client("sub-admin", "tenant-a", "administrator");

        var started = await alice.PostAsJsonAsync("/api/agent/runs",
            new { goal = "what should I check for payments-api" });
        var run = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal("user-123456789", run!.CreatedBy);
        Assert.Equal("alice.username", run.CreatedByDisplayName);

        var audit = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        var eventEntry = Assert.Single(audit!, entry => entry.Action == "agent.run.start");
        Assert.Equal("user-123456789", eventEntry.ActorId);
        Assert.Equal("alice.username", eventEntry.ActorDisplayName);
    }

    [Fact]
    public async Task MissingNameAndUsernameLeavesDisplayNameEmptyWithoutInventingOne()
    {
        using var factory = new TestWebApplicationFactory();
        using var subject = factory.Client("99999999-aaaa-bbbb-cccc-123456789012", "tenant-a",
            "employee", "engineering", includeUsername: false);
        using var admin = factory.Client("sub-admin", "tenant-a", "administrator");

        var started = await subject.PostAsJsonAsync("/api/agent/runs",
            new { goal = "what should I check for payments-api" });
        var run = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal("99999999-aaaa-bbbb-cccc-123456789012", run!.CreatedBy);
        Assert.Null(run.CreatedByDisplayName);

        var audit = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        var eventEntry = Assert.Single(audit!, entry => entry.Action == "agent.run.start");
        Assert.Equal("99999999-aaaa-bbbb-cccc-123456789012", eventEntry.ActorId);
        Assert.Null(eventEntry.ActorDisplayName);
    }

    [Fact]
    public async Task HistoricalIdOnlyRecordsKeepSubjectIdAndShowNoInventedLabel()
    {
        using var factory = new TestWebApplicationFactory();
        var subject = "12345678-9abc-def0-1234-56789abcdef0";
        await factory.Audit.RecordAsync("tenant-a", subject, "legacy.event", "runbook",
            null, "old row", null, default);
        await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2",
            "Historical ticket", subject, DateTimeOffset.UtcNow, default);
        var oldRun = new AgentRun(Guid.NewGuid(), "tenant-a", subject, "historical run",
            AgentRunStatus.Completed, StepsUsed: 1, MaxSteps: 8, CreatedAt: DateTimeOffset.UtcNow,
            CompletedAt: DateTimeOffset.UtcNow);
        await factory.AgentRuns.SaveRunAsync(oldRun, default);

        using var admin = factory.Client("sub-admin", "tenant-a", "administrator");
        var audit = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        var legacy = Assert.Single(audit!, entry => entry.Action == "legacy.event");
        Assert.Equal(subject, legacy.ActorId);
        Assert.Null(legacy.ActorDisplayName);

        var tickets = await admin.GetFromJsonAsync<IncidentListDto>("/api/incidents", Json);
        var ticket = Assert.Single(tickets!.Tickets);
        Assert.Equal(subject, ticket.CreatedBy);
        Assert.Null(ticket.CreatedByDisplayName);

        using var owner = factory.Client(subject, "tenant-a", "employee", "engineering",
            includeUsername: false);
        var detail = await owner.GetFromJsonAsync<RunDetailDto>($"/api/agent/runs/{oldRun.Id}", Json);
        Assert.Equal(subject, detail!.Run.CreatedBy);
        Assert.Null(detail.Run.CreatedByDisplayName);
    }

    [Fact]
    public async Task ApprovedTicketCapturesOpenedByAndResolvedByDisplayNames()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"open a ticket","action":"tool","tool":"create_incident_ticket","arguments":{"service":"payments-api","summary":"Elevated 503 rate","severity":"SEV-2"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"Ticket recorded."}""");
        using var alice = factory.Client("sub-alice", "tenant-a", "employee", "engineering",
            name: "Alice Example", username: "alice");
        using var admin = factory.Client("sub-admin", "tenant-a", "administrator",
            name: "Admin Example", username: "admin");

        var started = await alice.PostAsJsonAsync("/api/agent/runs",
            new { goal = "open a ticket for payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("WaitingForApproval", waiting!.Status);

        var pending = await admin.GetFromJsonAsync<List<ApprovalContextDto>>("/api/agent/approvals", Json);
        var approval = Assert.Single(pending!);
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var open = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents", Json);
        var ticket = Assert.Single(open!.Tickets);
        Assert.Equal("sub-alice", ticket.CreatedBy);
        Assert.Equal("Alice Example", ticket.CreatedByDisplayName);

        var resolved = await admin.PostAsync($"/api/admin/incidents/{ticket.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.OK, resolved.StatusCode);

        var resolvedTicket = await resolved.Content.ReadFromJsonAsync<IncidentTicketDto>(Json);
        Assert.Equal("sub-admin", resolvedTicket!.ResolvedBy);
        Assert.Equal("Admin Example", resolvedTicket.ResolvedByDisplayName);
        Assert.Equal("sub-alice", resolvedTicket.CreatedBy);
        Assert.Equal("Alice Example", resolvedTicket.CreatedByDisplayName);

        var audit = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        var eventEntry = Assert.Single(audit!, entry => entry.Action == "incident.resolve");
        Assert.Equal("sub-admin", eventEntry.ActorId);
        Assert.Equal("Admin Example", eventEntry.ActorDisplayName);
    }

    [Fact]
    public async Task DisplayNamesAreTenantScopedAndAuthorizationStillUsesSubjectIds()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"nothing to do","action":"answer","answer":"Done A."}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"nothing to do","action":"answer","answer":"Done B."}""");
        using var tenantAUser = factory.Client("shared-subject", "tenant-a", "employee", "engineering",
            name: "Name From Tenant A");
        using var tenantBUser = factory.Client("shared-subject", "tenant-b", "employee", "engineering",
            name: "Name From Tenant B");
        using var tenantAAdmin = factory.Client("admin-a", "tenant-a", "administrator",
            name: "Tenant A Admin");
        using var tenantBAdmin = factory.Client("admin-b", "tenant-b", "administrator",
            name: "Tenant B Admin");

        var startedA = await tenantAUser.PostAsJsonAsync("/api/agent/runs", new { goal = "tenant A run goal" });
        var runA = await startedA.Content.ReadFromJsonAsync<RunDto>(Json);
        var startedB = await tenantBUser.PostAsJsonAsync("/api/agent/runs", new { goal = "tenant B run goal" });
        var runB = await startedB.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal("Name From Tenant A", runA!.CreatedByDisplayName);
        Assert.Equal("Name From Tenant B", runB!.CreatedByDisplayName);

        // Each tenant lists only its own run and its own display-name snapshot.
        var listA = await tenantAAdmin.GetFromJsonAsync<List<RunDto>>("/api/agent/runs", Json);
        var onlyA = Assert.Single(listA!);
        Assert.Equal(runA.Id, onlyA.Id);
        Assert.Equal("Name From Tenant A", onlyA.CreatedByDisplayName);

        var listAForB = await tenantBUser.GetFromJsonAsync<List<RunDto>>("/api/agent/runs", Json);
        var onlyB = Assert.Single(listAForB!);
        Assert.Equal(runB.Id, onlyB.Id);
        Assert.Equal("Name From Tenant B", onlyB.CreatedByDisplayName);

        // Cross-tenant read stays 404, and tenant B's audit contains no tenant-A identity.
        Assert.Equal(HttpStatusCode.NotFound,
            (await tenantBUser.GetAsync($"/api/agent/runs/{runA.Id}")).StatusCode);
        var auditB = await tenantBAdmin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);
        Assert.DoesNotContain(auditB!, entry =>
            entry.ActorId == "shared-subject" && entry.ActorDisplayName == "Name From Tenant A");
        Assert.Contains(auditB!, entry =>
            entry.Action == "agent.run.start" && entry.ActorId == "shared-subject" &&
            entry.ActorDisplayName == "Name From Tenant B");

        // Ownership compares the stable subject id, not the display name: a different subject with
        // the same human-readable name cannot read another user's run.
        using var sameNameOtherSubject = factory.Client("other-subject", "tenant-a", "employee", "engineering",
            name: "Name From Tenant A");
        Assert.Equal(HttpStatusCode.NotFound,
            (await sameNameOtherSubject.GetAsync($"/api/agent/runs/{runA.Id}")).StatusCode);

        // Tickets are also tenant-scoped and carry their own tenant's display snapshot.
        await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2", "Tenant A ticket",
            "shared-subject", DateTimeOffset.UtcNow, default, "Name From Tenant A");
        await factory.Tickets.CreateAsync("tenant-b", "payments-api", "SEV-2", "Tenant B ticket",
            "shared-subject", DateTimeOffset.UtcNow, default, "Name From Tenant B");
        var ticketsB = await tenantBAdmin.GetFromJsonAsync<IncidentListDto>("/api/incidents", Json);
        var ticketOnlyB = Assert.Single(ticketsB!.Tickets);
        Assert.Equal("Tenant B ticket", ticketOnlyB.Summary);
        Assert.Equal("Name From Tenant B", ticketOnlyB.CreatedByDisplayName);
        Assert.Equal("shared-subject", ticketOnlyB.CreatedBy);
    }

    private sealed record RunDto(
        Guid Id, string Status, string? Answer, string CreatedBy, string? CreatedByDisplayName);

    private sealed record RunDetailDto(RunDto Run, List<ApprovalDto> Approvals);

    private sealed record ApprovalDto(
        Guid Id, string RequestedBy, string? RequestedByDisplayName,
        string? DecidedBy, string? DecidedByDisplayName);

    private sealed record ApprovalContextDto(
        Guid Id, Guid RunId, string RequestedBy, string? RequestedByDisplayName);

    private sealed record AuditDto(
        Guid Id, string ActorId, string ActorDisplayName, string Action);

    private sealed record IncidentListDto(string Source, string Status, string? Message, List<IncidentTicketDto> Tickets);

    private sealed record IncidentTicketDto(
        Guid? Id, string Summary, string? CreatedBy, string? CreatedByDisplayName,
        string? ResolvedBy, string? ResolvedByDisplayName);
}
