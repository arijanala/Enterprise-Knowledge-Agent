using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace KnowledgeAgent.SecurityTests;

/// <summary>
/// Team workspace: a run owner can share a run read-only with a team they belong to. The team sees
/// the timeline, but cannot cancel the run or change sharing, and nothing crosses a tenant boundary.
/// </summary>
public sealed class TeamWorkspaceTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task SharingARunWithATeamLetsThatTeamReadItButNotControlIt()
    {
        using var factory = new TestWebApplicationFactory();
        // The run records a read-only tool observation so the test can prove shared viewers see
        // the full transcript, including observations, by design.
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"check health","action":"tool","tool":"get_service_health","arguments":{"service":"payments-api"}}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var bob = factory.Client("bob", "tenant-a", "employee", "engineering");
        using var carol = factory.Client("carol", "tenant-a", "employee", "hr");
        using var aliceTenantB = factory.Client("alice", "tenant-b", "employee", "engineering");

        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "check payments-api health" });
        started.EnsureSuccessStatusCode();
        var runId = (await started.Content.ReadFromJsonAsync<SharedRunDto>(Json))!.Id;

        // Before sharing, a teammate cannot read the run or see it in the team list.
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/agent/runs/{runId}")).StatusCode);
        Assert.Empty((await bob.GetFromJsonAsync<List<SharedRunDto>>("/api/agent/runs?shared=true", Json))!);
        Assert.Equal(0, (await bob.GetFromJsonAsync<RunCountDto>("/api/agent/runs/count?shared=true", Json))!.Total);

        // A teammate cannot change sharing on someone else's run.
        Assert.Equal(HttpStatusCode.NotFound,
            (await bob.PutAsJsonAsync($"/api/agent/runs/{runId}/share",
                new { groups = new[] { "engineering" } })).StatusCode);

        // A run can only be shared with a team the owner belongs to.
        Assert.Equal(HttpStatusCode.BadRequest,
            (await alice.PutAsJsonAsync($"/api/agent/runs/{runId}/share",
                new { groups = new[] { "hr" } })).StatusCode);

        var shared = await alice.PutAsJsonAsync($"/api/agent/runs/{runId}/share",
            new { groups = new[] { "engineering" } });
        shared.EnsureSuccessStatusCode();
        var sharedRun = await shared.Content.ReadFromJsonAsync<SharedRunDto>(Json);
        Assert.Contains("engineering", sharedRun!.SharedGroups);

        // The teammate can now read the run, follow its events and see it in the team list, including
        // the recorded tool observation (full transcript is shared by design).
        var sharedDetail = await bob.GetFromJsonAsync<SharedDetailDto>($"/api/agent/runs/{runId}", Json);
        Assert.NotNull(sharedDetail);
        Assert.Contains(sharedDetail!.Steps, step =>
            step.Kind == "Observation" && step.Summary.Contains("payments-api"));
        (await bob.GetAsync($"/api/agent/runs/{runId}")).EnsureSuccessStatusCode();
        (await bob.GetAsync($"/api/agent/runs/{runId}/events")).EnsureSuccessStatusCode();
        var teamList = await bob.GetFromJsonAsync<List<SharedRunDto>>("/api/agent/runs?shared=true", Json);
        Assert.Equal(runId, Assert.Single(teamList!).Id);
        Assert.Equal(1, (await bob.GetFromJsonAsync<RunCountDto>("/api/agent/runs/count?shared=true", Json))!.Total);

        // Another team, another tenant and the owner's own list stay unchanged.
        Assert.Equal(HttpStatusCode.NotFound, (await carol.GetAsync($"/api/agent/runs/{runId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await aliceTenantB.GetAsync($"/api/agent/runs/{runId}")).StatusCode);
        Assert.Empty((await carol.GetFromJsonAsync<List<SharedRunDto>>("/api/agent/runs?shared=true", Json))!);
        Assert.Empty((await aliceTenantB.GetFromJsonAsync<List<SharedRunDto>>("/api/agent/runs?shared=true", Json))!);
        Assert.Equal(runId, Assert.Single(
            (await alice.GetFromJsonAsync<List<SharedRunDto>>("/api/agent/runs", Json))!).Id);

        // A shared viewer cannot cancel the run.
        Assert.Equal(HttpStatusCode.NotFound, (await bob.PostAsync($"/api/agent/runs/{runId}/cancel", null)).StatusCode);

        // The owner can withdraw sharing, and sharing changes are in the audit trail.
        var revoked = await alice.PutAsJsonAsync($"/api/agent/runs/{runId}/share",
            new { groups = Array.Empty<string>() });
        revoked.EnsureSuccessStatusCode();
        Assert.Empty((await revoked.Content.ReadFromJsonAsync<SharedRunDto>(Json))!.SharedGroups);
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"/api/agent/runs/{runId}")).StatusCode);
        Assert.Contains(factory.Audit.Entries, entry =>
            entry.Action == "agent.run.share" && entry.ActorId == "alice" &&
            entry.ResourceId == runId.ToString());
    }

    [Fact]
    public async Task ASharedViewerCannotDecideAnApproval()
    {
        using var factory = new TestWebApplicationFactory();
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var bob = factory.Client("bob", "tenant-a", "employee", "engineering");
        using var admin = factory.Client("admin", "tenant-a", "administrator");

        var started = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        started.EnsureSuccessStatusCode();
        var runId = (await started.Content.ReadFromJsonAsync<SharedRunDto>(Json))!.Id;
        var share = await alice.PutAsJsonAsync($"/api/agent/runs/{runId}/share",
            new { groups = new[] { "engineering" } });
        share.EnsureSuccessStatusCode();

        var approval = Assert.Single(
            (await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!,
            item => item.RunId == runId);
        // The viewer can read the shared run, but the approval inbox is administrator-only.
        (await bob.GetAsync($"/api/agent/runs/{runId}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden,
            (await bob.GetAsync("/api/agent/approvals")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await bob.PostAsJsonAsync($"/api/agent/runs/{runId}/approvals/{approval.Id}",
                new { decision = "approve" })).StatusCode);
        var pending = await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json);
        Assert.Equal("Pending", Assert.Single(pending!, item => item.RunId == runId).Decision);
    }

    private sealed record ApprovalDto(Guid Id, Guid RunId, string Decision);

    private sealed record SharedRunDto(Guid Id, string Status, string Goal, List<string> SharedGroups);

    private sealed record SharedStepDto(string Kind, string Summary);

    private sealed record SharedDetailDto(SharedRunDto Run, List<SharedStepDto> Steps);

    private sealed record RunCountDto(int Total);
}
