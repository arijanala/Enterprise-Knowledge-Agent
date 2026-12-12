using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace KnowledgeAgent.SecurityTests;

public sealed class AgentApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task StartingARunRequiresAuthentication()
    {
        using var factory = new TestWebApplicationFactory();
        using var anonymous = factory.CreateClient();

        var response = await anonymous.PostAsJsonAsync("/api/agent/runs", new { goal = "check the payment runbook" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task StartingARunReturnsTheCompletedRunAndItsTimeline()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var response = await client.PostAsJsonAsync("/api/agent/runs", new { goal = "what should I check for payments-api" });
        var run = await response.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal("Completed", run!.Status);
        Assert.Equal("No action needed.", run.Answer);

        var detail = await client.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{run.Id}", Json);
        Assert.Equal(2, detail!.Steps.Count);
        Assert.Equal("Thought", detail.Steps[0].Kind);
        Assert.Equal("Answer", detail.Steps[1].Kind);
    }

    [Fact]
    public async Task AGoalOutsideTheBoundsIsRejected()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var response = await client.PostAsJsonAsync("/api/agent/runs", new { goal = "hi" });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task AnotherTenantCannotReadTheRun()
    {
        using var factory = new TestWebApplicationFactory();
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var otherTenant = factory.Client("alice", "tenant-b", "employee", "engineering");

        var created = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "inspect the payment runbook" });
        var run = await created.Content.ReadFromJsonAsync<RunDto>(Json);

        var response = await otherTenant.GetAsync($"/api/agent/runs/{run!.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task AnEmployeeCannotReadAnotherUsersRun()
    {
        using var factory = new TestWebApplicationFactory();
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var bob = factory.Client("bob", "tenant-a", "employee", "hr");

        var created = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "inspect the payment runbook" });
        var run = await created.Content.ReadFromJsonAsync<RunDto>(Json);

        var response = await bob.GetAsync($"/api/agent/runs/{run!.Id}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task PrivilegedRunWaitsForAnAdministratorDecision()
    {
        using var factory = new TestWebApplicationFactory();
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

        // The inbox is a decision surface: it must carry the goal, the impact and the evidence,
        // not only the tool name and raw arguments.
        Assert.Equal("restart payments-api", approval.Goal);
        Assert.Contains("Restart", approval.Impact);
        Assert.False(approval.Reversible);
        Assert.NotNull(approval.ExpiresAt);
        Assert.Contains(approval.Evidence, item => item.Title == "Why the agent wants this");

        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}",
            new { decision = "approve", comment = "Checked the queue." });
        var completed = await decided.Content.ReadFromJsonAsync<RunDto>(Json);

        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        Assert.Equal("Completed", completed!.Status);
        Assert.Equal("Restart recorded.", completed.Answer);

        var detail = await alice.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{waiting.Id}", Json);
        Assert.Contains(detail!.Steps, step => step.Kind == "ToolCall" && step.ToolName == "restart_service");
        Assert.Contains(detail.Steps, step => step.Kind == "Observation");
    }

    [Fact]
    public async Task AnEmployeeCannotDecideAnApproval()
    {
        using var factory = new TestWebApplicationFactory();
        var waiting = await StartPrivilegedRunAsync(factory);
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var approval = (await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!.Single();
        using var bob = factory.Client("bob", "tenant-a", "employee", "hr");

        var response = await bob.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TheRequesterCannotApproveTheirOwnCall()
    {
        using var factory = new TestWebApplicationFactory();
        var waiting = await StartPrivilegedRunAsync(factory, subject: "admin", role: "administrator");
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var approval = (await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!.Single();

        var response = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("cannot approve", body.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task AnApprovalCannotBeDecidedTwice()
    {
        using var factory = new TestWebApplicationFactory();
        var waiting = await StartPrivilegedRunAsync(factory);
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var approval = (await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!.Single();

        var first = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });
        var second = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "reject" });

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    [Fact]
    public async Task TheEventStreamReplaysStepsFromTheCursorAndEndsWithTheRun()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");
        var started = await client.PostAsJsonAsync("/api/agent/runs", new { goal = "what should I check for payments-api" });
        var run = await started.Content.ReadFromJsonAsync<RunDto>(Json);

        var body = await client.GetStringAsync($"/api/agent/runs/{run!.Id}/events?after=0");
        Assert.Contains("id: 1", body);
        Assert.Contains("event: step", body);
        Assert.Contains("event: end", body);
        Assert.Contains("\"status\":\"Completed\"", body);

        // A cursor past the last step replays no steps but still closes with the terminal run.
        var tail = await client.GetStringAsync($"/api/agent/runs/{run.Id}/events?after=99");
        Assert.DoesNotContain("event: step", tail);
        Assert.Contains("event: end", tail);

        // The browser's reconnect header is honoured when ?after is stale.
        using var replay = new HttpRequestMessage(HttpMethod.Get, $"/api/agent/runs/{run.Id}/events?after=0");
        replay.Headers.Add("Last-Event-ID", "99");
        var replayed = await (await client.SendAsync(replay)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("event: step", replayed);
    }

    [Fact]
    public async Task ApprovingAQueuedRunReturnsAcceptedAndTheWorkerCompletesIt()
    {
        using var factory = new TestWebApplicationFactory(queueRuns: true);

        var waiting = await StartPrivilegedRunAsync(factory);
        Assert.Equal("Queued", waiting.Status);
        // The worker consumes the privileged decision, then this answer when it resumes.
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"Restart recorded."}""");

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var approval = await WaitForPendingApprovalAsync(admin);
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{approval.Id}", new { decision = "approve" });

        // The decision is recorded and the plan continues on the queue worker; the approver's
        // request must not hold the model call open.
        Assert.Equal(HttpStatusCode.Accepted, decided.StatusCode);
        var queued = await decided.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("Queued", queued!.Status);

        var completed = await WaitForStatusAsync(admin, waiting.Id, "Completed");
        Assert.Equal("Restart recorded.", completed.Answer);

        var detail = await admin.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{waiting.Id}", Json);
        Assert.Single(detail!.Steps, step => step.Kind == "ToolCall" && step.ToolName == "restart_service");
    }

    private static async Task<ApprovalDto> WaitForPendingApprovalAsync(HttpClient admin)
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            var pending = await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json);
            if (pending is { Count: > 0 }) return pending[0];
            await Task.Delay(200);
        }

        throw new TimeoutException("No pending approval appeared.");
    }

    private static async Task<RunDto> WaitForStatusAsync(HttpClient client, Guid runId, string status)
    {
        RunDto? last = null;
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            // The run endpoint answers with the run envelope, not a bare run.
            var detail = await client.GetFromJsonAsync<RunDetailDto>($"/api/agent/runs/{runId}", Json);
            last = detail?.Run;
            if (last?.Status == status) return last;
            await Task.Delay(200);
        }

        throw new TimeoutException($"The run did not reach {status}; last was {last?.Status}.");
    }

    private static async Task<RunDto> StartPrivilegedRunAsync(
        TestWebApplicationFactory factory, string subject = "alice", string role = "employee")
    {
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        using var client = factory.Client(subject, "tenant-a", role, subject == "alice" ? "engineering" : "");
        var response = await client.PostAsJsonAsync("/api/agent/runs", new { goal = "restart payments-api" });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<RunDto>(Json))!;
    }

    private sealed record RunDto(Guid Id, string Status, string? Answer);
    private sealed record RunDetailDto(RunDto Run);
    private sealed record DetailDto(List<StepDto> Steps);
    private sealed record StepDto(string Kind, string? ToolName);
    private sealed record EvidenceDto(string Kind, string Title, string Detail);
    private sealed record ApprovalDto(
        Guid Id, Guid RunId, string ToolName, string Decision, string Goal, string Impact,
        bool Reversible, DateTimeOffset? ExpiresAt, List<string> PriorTools, List<EvidenceDto> Evidence);
}
