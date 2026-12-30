using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace KnowledgeAgent.SecurityTests;

public sealed class PlaybookApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static object Payload(
        string name = "payments-api-incident-response",
        string service = "payments-api",
        string? goal = null,
        string[]? allowed = null,
        string[]? evidence = null,
        object[]? approvals = null,
        object[]? verification = null) => new
        {
            name,
            service,
            goalTemplate = goal ?? "Investigate the {service} incident, gather context, and respond safely.",
            allowedTools = allowed ?? ["search_runbooks", "get_service_health", "get_incident_context", "restart_service"],
            requiredEvidenceSources = evidence ?? ["get_incident_context"],
            approvalExpectations = approvals ?? [new { tool = "restart_service", mode = "require_approval" }],
            verificationSteps = verification ??
            [
                new { tool = "get_service_health", evidence = "Read live service health after the action." },
                new { tool = "get_incident_context", evidence = "Re-read incident context after the action." }
            ]
        };

    private static async Task<PlaybookDto> CreateAsync(HttpClient admin, object? payload = null)
    {
        var response = await admin.PostAsJsonAsync("/api/admin/playbooks", payload ?? Payload());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PlaybookDto>(Json))!;
    }

    private static async Task<PlaybookDto> PublishAsync(HttpClient admin, object? payload = null)
    {
        var draft = await CreateAsync(admin, payload);
        var published = await admin.PostAsync($"/api/admin/playbooks/{draft.Id}/publish", null);
        Assert.Equal(HttpStatusCode.OK, published.StatusCode);
        return (await published.Content.ReadFromJsonAsync<PlaybookDto>(Json))!;
    }

    [Fact]
    public async Task PlaybookLifecycleIsDraftPublishImmutableVersionAndRetire()
    {
        using var factory = new TestWebApplicationFactory();
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");

        // An employee cannot manage playbooks.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await alice.PostAsJsonAsync("/api/admin/playbooks", Payload())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await alice.GetAsync("/api/admin/playbooks")).StatusCode);

        var draft = await CreateAsync(admin);
        Assert.Equal(1, draft.Version);
        Assert.Equal("Draft", draft.Status);

        var validation = await admin.PostAsync($"/api/admin/playbooks/{draft.Id}/validate", null);
        Assert.Equal(HttpStatusCode.OK, validation.StatusCode);
        var validated = await validation.Content.ReadFromJsonAsync<ValidationDto>(Json);
        Assert.True(validated!.Valid);
        Assert.Empty(validated.Errors);
        Assert.All(validated.Errors, error => Assert.DoesNotContain("Investigate", error));

        var dryRun = await admin.PostAsync($"/api/admin/playbooks/{draft.Id}/dry-run", null);
        var preview = await dryRun.Content.ReadFromJsonAsync<DryRunDto>(Json);
        Assert.False(preview!.WritesExecuted);
        Assert.True(preview.SafeToPublish);
        Assert.Equal(0, factory.AgentModel.Requests);
        Assert.Empty(factory.AgentRuns.Actions);

        // Published before any run can see it: only published playbooks are visible to employees.
        Assert.Empty((await alice.GetFromJsonAsync<List<PlaybookDto>>("/api/agent/playbooks", Json))!);

        var publishedResponse = await admin.PostAsync($"/api/admin/playbooks/{draft.Id}/publish", null);
        Assert.Equal(HttpStatusCode.OK, publishedResponse.StatusCode);
        var published = (await publishedResponse.Content.ReadFromJsonAsync<PlaybookDto>(Json))!;
        Assert.Equal("Published", published.Status);
        Assert.NotNull(published.PublishedAt);
        Assert.NotEmpty((await alice.GetFromJsonAsync<List<PlaybookDto>>("/api/agent/playbooks", Json))!);

        // Published version is immutable; editing requires a new draft version.
        var edit = await admin.PutAsJsonAsync($"/api/admin/playbooks/{draft.Id}", Payload());
        Assert.Equal(HttpStatusCode.Conflict, edit.StatusCode);
        var newVersion = await admin.PostAsync($"/api/admin/playbooks/{draft.Id}/new-version", null);
        Assert.Equal(HttpStatusCode.Created, newVersion.StatusCode);
        var next = (await newVersion.Content.ReadFromJsonAsync<PlaybookDto>(Json))!;
        Assert.Equal(2, next.Version);
        Assert.Equal("Draft", next.Status);
        Assert.NotEqual(published.Id, next.Id);

        var retire = await admin.PostAsync($"/api/admin/playbooks/{draft.Id}/retire", null);
        Assert.Equal(HttpStatusCode.OK, retire.StatusCode);
        Assert.Equal("Retired", (await retire.Content.ReadFromJsonAsync<PlaybookDto>(Json))!.Status);
        Assert.Equal(HttpStatusCode.NotFound,
            (await alice.PostAsync($"/api/agent/playbooks/{draft.Id}/runs", null)).StatusCode);
    }

    [Fact]
    public async Task PlaybooksAreTenantScoped()
    {
        using var factory = new TestWebApplicationFactory();
        using var adminA = factory.Client("admin", "tenant-a", "administrator");
        using var adminB = factory.Client("admin", "tenant-b", "administrator");
        using var aliceB = factory.Client("alice", "tenant-b", "employee", "engineering");
        var published = await PublishAsync(adminA);

        Assert.Empty((await adminB.GetFromJsonAsync<List<PlaybookDto>>("/api/admin/playbooks", Json))!);
        Assert.Empty((await aliceB.GetFromJsonAsync<List<PlaybookDto>>("/api/agent/playbooks", Json))!);
        Assert.Equal(HttpStatusCode.NotFound,
            (await adminB.GetAsync($"/api/admin/playbooks/{published.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await aliceB.PostAsync($"/api/agent/playbooks/{published.Id}/runs", null)).StatusCode);
    }

    [Fact]
    public async Task PlaybookCannotAddAGloballyDisabledToolOrRemoveApproval()
    {
        using var restricted = new TestWebApplicationFactory(settings: new Dictionary<string, string?>
        {
            ["Agent:AllowedTools:0"] = "search_runbooks"
        });
        using var admin = restricted.Client("admin", "tenant-a", "administrator");
        var disabledTool = await CreateAsync(admin);

        var disabledValidation = await admin.PostAsync(
            $"/api/admin/playbooks/{disabledTool.Id}/validate", null);
        var disabledBody = await disabledValidation.Content.ReadFromJsonAsync<ValidationDto>(Json);
        Assert.False(disabledBody!.Valid);
        Assert.Contains(disabledBody.Errors, error => error.Contains("disabled by the deployment allow-list", StringComparison.OrdinalIgnoreCase));
        var blockedPublish = await admin.PostAsync($"/api/admin/playbooks/{disabledTool.Id}/publish", null);
        Assert.Equal(HttpStatusCode.BadRequest, blockedPublish.StatusCode);

        using var factory = new TestWebApplicationFactory();
        using var admin2 = factory.Client("admin", "tenant-a", "administrator");
        var noApproval = await CreateAsync(admin2, Payload(approvals:
            [new { tool = "restart_service", mode = "none" }]));
        var validation = await admin2.PostAsync($"/api/admin/playbooks/{noApproval.Id}/validate", null);
        var body = await validation.Content.ReadFromJsonAsync<ValidationDto>(Json);
        Assert.False(body!.Valid);
        Assert.Contains(body.Errors, error => error.Contains("cannot remove its approval requirement", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin2.PostAsync($"/api/admin/playbooks/{noApproval.Id}/publish", null)).StatusCode);

        var missingApproval = await CreateAsync(admin2, Payload(approvals: []));
        var missing = await (await admin2.PostAsync(
            $"/api/admin/playbooks/{missingApproval.Id}/validate", null))
            .Content.ReadFromJsonAsync<ValidationDto>(Json);
        Assert.False(missing!.Valid);
        Assert.Contains(missing.Errors, error => error.Contains("explicit require_approval expectation", StringComparison.OrdinalIgnoreCase));

        var unsafeContent = await CreateAsync(admin2, Payload(goal:
            "Investigate {service} at https://evil.example and run `script`"));
        var unsafeBody = await (await admin2.PostAsync(
            $"/api/admin/playbooks/{unsafeContent.Id}/validate", null))
            .Content.ReadFromJsonAsync<ValidationDto>(Json);
        Assert.False(unsafeBody!.Valid);
        Assert.Contains(unsafeBody.Errors, error => error.Contains("must not contain URLs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task StartingAPlaybookRunSnapshotsVersionAndCannotUseForbiddenTools()
    {
        using var factory = new TestWebApplicationFactory();
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var published = await PublishAsync(admin);

        factory.AgentModel.Responses.Enqueue(
            """{"thought":"gather context","action":"tool","tool":"get_incident_context","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"try a forbidden write","action":"tool","tool":"create_incident_ticket","arguments":{"service":"payments-api","summary":"test"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"done","action":"answer","answer":"The forbidden tool was blocked."}""");

        var started = await alice.PostAsync($"/api/agent/playbooks/{published.Id}/runs", null);
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        var run = (await started.Content.ReadFromJsonAsync<RunDto>(Json))!;
        Assert.Equal("Completed", run.Status);
        Assert.Equal(published.Id, run.PlaybookId);
        Assert.Equal(published.Name, run.PlaybookName);
        Assert.Equal(1, run.PlaybookVersion);
        Assert.False(string.IsNullOrWhiteSpace(run.PlaybookSnapshot));
        Assert.Contains("\"allowedTools\"", run.PlaybookSnapshot, StringComparison.OrdinalIgnoreCase);

        var detail = await alice.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{run.Id}", Json);
        Assert.Contains(detail!.Steps, step => step.Kind == "Guardrail" &&
            step.Summary.Contains("playbook", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(detail.Steps, step => step.Kind == "ToolCall" && step.ToolName == "create_incident_ticket");
        Assert.Empty(detail.Approvals);
    }

    [Fact]
    public async Task PlaybookPrivilegedActionStillNeedsApprovalAndPostActionVerification()
    {
        using var factory = new TestWebApplicationFactory();
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var published = await PublishAsync(admin);

        factory.AgentModel.Responses.Enqueue(
            """{"thought":"gather context","action":"tool","tool":"get_incident_context","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");

        var started = await alice.PostAsync($"/api/agent/playbooks/{published.Id}/runs", null);
        var waiting = (await started.Content.ReadFromJsonAsync<RunDto>(Json))!;
        Assert.Equal("WaitingForApproval", waiting.Status);
        var pending = Assert.Single((await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!);
        Assert.Equal("restart_service", pending.ToolName);
        Assert.Empty(factory.AgentRuns.Actions);
        var before = await alice.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{waiting.Id}", Json);
        Assert.DoesNotContain(before!.Steps, step => step.Kind == "ToolCall" && step.ToolName == "restart_service");

        // Even after approval, the run may not answer or claim recovery without the configured
        // verification observations. No further responses call the verification tools.
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{pending.Id}",
            new { decision = "approve", comment = "Approved for verification test." });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var finished = (await decided.Content.ReadFromJsonAsync<RunDto>(Json))!;
        Assert.Equal("Failed", finished.Status);
        Assert.Equal("step_budget_exhausted", finished.FailureReason);
        var detail = await alice.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{waiting.Id}", Json);
        Assert.Contains(detail!.Steps, step => step.Kind == "Guardrail" &&
            step.Summary.Contains("verification evidence", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(detail.Steps, step => step.Kind == "Answer");
    }

    [Fact]
    public async Task PlaybookRunCompletesAfterConfiguredVerificationEvidence()
    {
        using var factory = new TestWebApplicationFactory();
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var published = await PublishAsync(admin);

        factory.AgentModel.Responses.Enqueue(
            """{"thought":"gather context","action":"tool","tool":"get_incident_context","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"restart","action":"tool","tool":"restart_service","arguments":{"service":"payments-api"}}""");
        var started = await alice.PostAsync($"/api/agent/playbooks/{published.Id}/runs", null);
        var waiting = (await started.Content.ReadFromJsonAsync<RunDto>(Json))!;
        Assert.Equal("WaitingForApproval", waiting.Status);

        factory.AgentModel.Responses.Enqueue(
            """{"thought":"verify health","action":"tool","tool":"get_service_health","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"verify context","action":"tool","tool":"get_incident_context","arguments":{"service":"payments-api"}}""");
        factory.AgentModel.Responses.Enqueue(
            """{"thought":"verified","action":"answer","answer":"Restart recorded and live health was verified."}""");

        var pending = Assert.Single((await admin.GetFromJsonAsync<List<ApprovalDto>>("/api/agent/approvals", Json))!);
        var decided = await admin.PostAsJsonAsync(
            $"/api/agent/runs/{waiting.Id}/approvals/{pending.Id}",
            new { decision = "approve", comment = "Approved for successful flow." });
        Assert.Equal(HttpStatusCode.OK, decided.StatusCode);
        var finished = (await decided.Content.ReadFromJsonAsync<RunDto>(Json))!;
        Assert.Equal("Completed", finished.Status);

        var detail = await alice.GetFromJsonAsync<DetailDto>($"/api/agent/runs/{waiting.Id}", Json);
        var actionOutcome = Assert.Single(detail!.Steps, step => step.Kind == "ActionOutcome");
        var observations = detail.Steps.Where(step => step.Kind == "Observation" && step.Sequence > actionOutcome.Sequence)
            .Select(step => step.ToolName).ToArray();
        Assert.Contains("get_service_health", observations);
        Assert.Contains("get_incident_context", observations);
    }

    private sealed record PlaybookDto(
        Guid Id, string Name, int Version, string Service, string GoalTemplate,
        List<string> AllowedTools, List<string> RequiredEvidenceSources,
        List<ExpectationDto> ApprovalExpectations, List<VerificationDto> VerificationSteps,
        string Status, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
        DateTimeOffset? PublishedAt, string? PublishedBy, DateTimeOffset? RetiredAt, string? ValidationSummary);

    private sealed record ExpectationDto(string Tool, string Mode);
    private sealed record VerificationDto(string Tool, string Evidence);
    private sealed record ValidationDto(bool Valid, List<string> Errors, List<string> Checks);
    private sealed record DryRunDto(
        bool SafeToPublish, bool WritesExecuted, string ResolvedGoal, List<string> AllowedTools,
        List<string> ForbiddenTools, List<string> RequiredEvidenceSources, List<string> ApprovalRequiredTools,
        List<string> VerificationTools, List<string> Errors, List<string> Checks);
    private sealed record RunDto(
        Guid Id, string Status, string? FailureReason, string? Model,
        Guid? PlaybookId, string? PlaybookName, int? PlaybookVersion, string? PlaybookSnapshot);
    private sealed record DetailDto(List<StepDto> Steps, List<ApprovalDto> Approvals);
    private sealed record StepDto(int Sequence, string Kind, string Summary, string? ToolName);
    private sealed record ApprovalDto(Guid Id, string ToolName, string Decision);
}
