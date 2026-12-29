using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace KnowledgeAgent.SecurityTests;

/// <summary>
/// End-to-end checks for server-side approval rules: a disabled tool never reaches the inbox and
/// writes a policy audit event, and the inbox shows the environment, matched rule and limits.
/// </summary>
public sealed class ApprovalPolicyApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task DisabledToolNeverReachesTheApprovalInboxAndIsAudited()
    {
        using var factory = new TestWebApplicationFactory(settings: new Dictionary<string, string?>
        {
            ["Agent:ApprovalEnvironment"] = "production",
            ["Agent:ApprovalRules:0:Tool"] = "restart_service",
            ["Agent:ApprovalRules:0:Environment"] = "production",
            ["Agent:ApprovalRules:0:Action"] = "disable"
        });
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"The restart is blocked by policy."}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");

        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        var run = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.Equal("Completed", run!.Status);
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var pending = await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json);
        Assert.Empty(pending!);
        Assert.DoesNotContain(factory.Audit.Entries, entry => entry.Action.StartsWith("agent.approval.approve"));
        var entry = Assert.Single(factory.Audit.Entries, item => item.Action == "agent.approval.policy");
        Assert.Equal("alice", entry.ActorId);
        Assert.Equal(run.Id.ToString(), entry.ResourceId);
        Assert.Contains("tool=restart_service", entry.Detail);
        Assert.Contains("environment=production", entry.Detail);
        Assert.Contains("rule=ApprovalRules[0]", entry.Detail);
        Assert.Contains("decision=denied", entry.Detail);
        Assert.DoesNotContain("token", entry.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ApprovalInboxShowsTheEnvironmentMatchedRuleAndLimits()
    {
        using var factory = new TestWebApplicationFactory(settings: new Dictionary<string, string?>
        {
            ["Agent:ApprovalEnvironment"] = "production",
            ["Agent:ApprovalRules:0:Tool"] = "restart_service",
            ["Agent:ApprovalRules:0:Environment"] = "production",
            ["Agent:ApprovalRules:0:Action"] = "require_approval"
        });
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"Restart recorded."}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("WaitingForApproval", waiting!.Status);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var pending = await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json);
        var approval = Assert.Single(pending!);
        Assert.True(approval.PolicyAllowed);
        Assert.Equal("production", approval.PolicyEnvironment);
        Assert.Equal("ApprovalRules[0]", approval.PolicyRule);
        Assert.Contains("approval required for 'restart_service'", approval.PolicySummary);

        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var audit = Assert.Single(factory.Audit.Entries, item => item.Action == "agent.approval.approve");
        Assert.Contains("environment=production", audit.Detail);
        Assert.Contains("rule=ApprovalRules[0]", audit.Detail);
        Assert.Contains("policy=allowed", audit.Detail);
    }

    [Fact]
    public async Task TicketCreationWaitsForApprovalBeforeWriting()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"open a ticket","action":"tool","tool":"create_incident_ticket","arguments":{"service":"payments-api","summary":"Elevated 503 rate","severity":"SEV-2"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"Ticket recorded."}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");

        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "open a ticket for payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal("WaitingForApproval", waiting!.Status);
        var before = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=open", Json);
        Assert.Empty(before!.Tickets);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var approval = Assert.Single((await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!);
        Assert.Equal("create_incident_ticket", approval.ToolName);
        Assert.Contains("Creates an incident ticket", approval.Impact);
        Assert.False(approval.Reversible);

        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);

        var after = await alice.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=open", Json);
        var ticket = Assert.Single(after!.Tickets);
        Assert.Equal("payments-api", ticket.Service);
        Assert.Equal("SEV-2", ticket.Severity);
    }

    [Fact]
    public async Task ExpiredApprovalCannotBeApprovedThroughTheApi()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("WaitingForApproval", waiting!.Status);

        // Age the stored request beyond the 72-hour decision window.
        var approval = Assert.Single(factory.AgentRuns.Approvals);
        await factory.AgentRuns.SaveApprovalAsync(approval with { CreatedAt = DateTimeOffset.UtcNow.AddHours(-73) }, default);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.Conflict, decided.StatusCode);
        Assert.Contains("expired", await decided.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        var stored = Assert.Single(factory.AgentRuns.Approvals);
        Assert.Equal("Pending", stored.Decision.ToString());
        var run = await factory.AgentRuns.GetRunAsync(waiting.Id, "tenant-a", default);
        Assert.Equal("WaitingForApproval", run!.Status.ToString());
    }

    [Fact]
    public async Task ApprovalRequestedUnderADifferentPolicyCannotBeApprovedThroughTheApi()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("WaitingForApproval", waiting!.Status);

        // Simulate a deployment that changed the approval policy after the request was stored.
        var approval = Assert.Single(factory.AgentRuns.Approvals);
        await factory.AgentRuns.SaveApprovalAsync(approval with { PolicyFingerprint = "old-policy-fingerprint" }, default);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.Conflict, decided.StatusCode);
        Assert.Contains("policy changed", await decided.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Pending", Assert.Single(factory.AgentRuns.Approvals).Decision.ToString());
        Assert.Contains(factory.Audit.Entries, entry =>
            entry.Action == "agent.approval.policy" && entry.Detail != null && entry.Detail.Contains("reason=policy_changed"));
        Assert.Equal("WaitingForApproval",
            (await factory.AgentRuns.GetRunAsync(waiting.Id, "tenant-a", default))!.Status.ToString());
    }

    [Fact]
    public async Task ApprovalCannotBeDecidedAfterTheRunIsCancelledThroughTheApi()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        var waiting = await started.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("WaitingForApproval", waiting!.Status);
        var approval = Assert.Single(factory.AgentRuns.Approvals);

        var cancelled = await alice.PostAsync($"/api/agent/runs/{waiting.Id}/cancel", null);
        Assert.Equal(HttpStatusCode.OK, cancelled.StatusCode);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.Conflict, decided.StatusCode);
        var stored = Assert.Single(factory.AgentRuns.Approvals);
        Assert.Equal("Rejected", stored.Decision.ToString());
        Assert.Equal("Cancelled",
            (await factory.AgentRuns.GetRunAsync(waiting.Id, "tenant-a", default))!.Status.ToString());
    }

    private sealed record IncidentListDto(List<IncidentDto> Tickets);

    private sealed record IncidentDto(Guid Id, string Service, string Severity);

    private sealed record RunDto(Guid Id, string Status);
    private sealed record ApprovalDto(
        Guid Id, Guid RunId, string ToolName, string PolicyEnvironment, string PolicyRule,
        string PolicySummary, bool PolicyAllowed, string Impact, bool Reversible);
}
