using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentRunnerTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task CompletesWhenTheModelAnswersDirectly()
    {
        var store = new InMemoryAgentRunStore();
        var model = new ScriptedAgentModel(Answer("Check the payment runbook first."));
        var runner = CreateRunner(model, store, [new StubTool("search_runbooks")]);

        var run = await runner.StartAsync(new StartAgentRun("payments-api is returning 503s"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("Check the payment runbook first.", run.Answer);
        Assert.Equal(1, run.StepsUsed);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Collection(steps,
            step => Assert.Equal(AgentStepKind.Thought, step.Kind),
            step => Assert.Equal(AgentStepKind.Answer, step.Kind));
    }

    [Fact]
    public async Task ExecutesToolAndFeedsTheObservationBackToTheModel()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("search_runbooks", invoke: _ => ToolResult.Ok("runbook says check the queue depth"),
            parameters: [new ToolParameter("query", "string", "what to look for")]);
        var model = new ScriptedAgentModel(
            Tool("search_runbooks", new() { ["query"] = "503 payments" }),
            Answer("Queue depth is the first check."));
        var runner = CreateRunner(model, store, [tool]);

        var run = await runner.StartAsync(new StartAgentRun("payments-api is returning 503s"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(1, tool.Calls);
        Assert.Equal("503 payments", tool.LastArguments!["query"]);

        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Collection(steps,
            step => Assert.Equal(AgentStepKind.Thought, step.Kind),
            step => Assert.Equal(AgentStepKind.ToolCall, step.Kind),
            step => Assert.Equal(AgentStepKind.Observation, step.Kind),
            step => Assert.Equal(AgentStepKind.Thought, step.Kind),
            step => Assert.Equal(AgentStepKind.Answer, step.Kind));
        Assert.Contains("check the queue depth", model.Requests[1].UserPrompt);
    }

    [Fact]
    public async Task PausesForApprovalAndDoesNotInvokeThePrivilegedTool()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service to restart")]);
        var model = new ScriptedAgentModel(Tool("restart_service", new() { ["service"] = "payments-api" }));
        var runner = CreateRunner(model, store, [tool]);

        var run = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.WaitingForApproval, run.Status);
        Assert.Equal(0, tool.Calls);
        var approval = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Pending, approval.Decision);
        Assert.Equal("restart_service", approval.ToolName);
        Assert.Equal("alice", approval.RequestedBy);
    }

    [Fact]
    public async Task ExecutesPrivilegedToolOnlyAfterApproval()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            invoke: _ => ToolResult.Ok("restart recorded"), parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Answer("Restart was recorded after approval."));
        var runner = CreateRunner(model, store, [tool]);

        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);

        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        var completed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(1, tool.Calls);
    }

    [Fact]
    public async Task RejectedApprovalBecomesAGuardrailAndTheLoopContinues()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Answer("The restart was rejected, so escalate to the on-call lead."));
        var runner = CreateRunner(model, store, [tool]);

        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Rejected, "admin", "peak hours");

        var completed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(0, tool.Calls);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("rejected"));
    }

    [Fact]
    public async Task StopsAtTheStepBudget()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("search_runbooks", parameters: [new ToolParameter("query", "string", "query")]);
        var model = new ScriptedAgentModel(
            Tool("search_runbooks", new() { ["query"] = "one" }),
            Tool("search_runbooks", new() { ["query"] = "two" }),
            Tool("search_runbooks", new() { ["query"] = "three" }));
        var runner = CreateRunner(model, store, [tool], maxSteps: 2);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("step_budget_exhausted", run.FailureReason);
        Assert.Equal(2, run.StepsUsed);
        Assert.Equal(2, tool.Calls);
        Assert.Equal(2, model.Requests.Count);
    }

    [Fact]
    public async Task UnknownToolIsAGuardrailNotACrash()
    {
        var store = new InMemoryAgentRunStore();
        var model = new ScriptedAgentModel(
            Tool("drop_database", new() { ["name"] = "prod" }),
            Answer("That tool does not exist, so nothing was executed."));
        var runner = CreateRunner(model, store, [new StubTool("search_runbooks")]);

        var run = await runner.StartAsync(new StartAgentRun("do something unsafe"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("Unknown tool"));
    }

    [Fact]
    public async Task MissingRequiredArgumentIsAGuardrail()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            Tool("restart_service", new()),
            Answer("I need the service name before requesting a restart."));
        var runner = CreateRunner(model, store, [tool]);

        var run = await runner.StartAsync(new StartAgentRun("restart something"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(0, tool.Calls);
        // A call with missing arguments never reaches the approval gate.
        Assert.Empty(store.Approvals);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("Missing required argument"));
    }

    [Fact]
    public async Task DisabledToolCannotBeCalledThroughTheAllowList()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Answer("That tool is disabled here."));
        var runner = CreateRunner(model, store, [tool], allowedTools: ["search_runbooks"]);

        var run = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(0, tool.Calls);
        Assert.Empty(store.Approvals);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("disabled"));
    }

    [Fact]
    public async Task AnApprovedCallCannotRunTwiceWhenTheModelRepeatsIt()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            invoke: _ => ToolResult.Ok("restart recorded"), parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Answer("The restart already ran once."));
        var runner = CreateRunner(model, store, [tool]);

        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        var completed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, completed.Status);
        Assert.Equal(1, tool.Calls);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("already executed"));
    }

    [Fact]
    public async Task ModelFailureStopsTheRunWithoutThrowing()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("search_runbooks", parameters: [new ToolParameter("query", "string", "query")]);
        var model = new CountingFailModel();
        var runner = CreateRunner(model, store, [tool]);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("model_unavailable", run.FailureReason);
        Assert.Equal(2, model.Calls);
        Assert.Equal(0, tool.Calls);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
            step.Summary.Contains("Run failed before any action") &&
            step.Summary.Contains("No approved action was executed"));
    }

    [Fact]
    public async Task MalformedModelOutputBeforeAnyActionFailsAfterBoundedRetries()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("search_runbooks", parameters: [new ToolParameter("query", "string", "query")]);
        var model = new ScriptedAgentModel("not json one", "not json two", "not json three", Answer("never reached"));
        var runner = CreateRunner(model, store, [tool]);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("model_invalid_response", run.FailureReason);
        Assert.Equal(0, tool.Calls);
        // Two correction retries are allowed; the third malformed reply ends the run.
        Assert.Equal(3, model.Requests.Count);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ToolCall);
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
            step.Summary.Contains("Run failed before any action") &&
            step.Summary.Contains("invalid output 3 time(s)"));
    }

    [Fact]
    public async Task TransientModelFailureIsRetriedOnceThenCompletes()
    {
        var store = new InMemoryAgentRunStore();
        var model = new FailOnceThenAnswerModel(Answer("Checked after a retry."));
        var runner = CreateRunner(model, store, [new StubTool("search_runbooks")]);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("Checked after a retry.", run.Answer);
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public async Task PrivilegedActionFollowedByModelUnavailablePreservesOutcomeAndExecutesOnce()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("scale_deployment", requiresApproval: true,
            invoke: _ => ToolResult.Ok("The Kubernetes API accepted the scale request for 3 replica(s)."),
            parameters:
            [
                new ToolParameter("service", "string", "service"),
                new ToolParameter("replicas", "string", "replicas")
            ]);
        var model = new ScriptedThenFailModel(Tool("scale_deployment", new() { ["service"] = "payments-api", ["replicas"] = "3" }));
        var runner = CreateRunner(model, store, [tool]);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        var failed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal("model_unavailable", failed.FailureReason);
        Assert.Equal(1, tool.Calls);
        var storedApproval = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Approved, storedApproval.Decision);
        Assert.Equal("admin", storedApproval.DecidedBy);
        Assert.NotNull(storedApproval.ExecutedAt);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        var outcome = Assert.Single(steps, step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("approved by 'admin'", outcome.Summary);
        Assert.Contains("executed once", outcome.Summary);
        Assert.Contains("Integration result: succeeded", outcome.Summary);
        Assert.Contains("accepted the scale request", outcome.ToolResult);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
            step.Summary.Contains("Run failed after the approved action executed") &&
            step.Summary.Contains("not retried") &&
            step.Summary.Contains("did not complete"));
        Assert.Single(steps, step => step.Kind == AgentStepKind.ToolCall);
        // The bounded provider retry happens for the model call only; the action itself is not repeated.
        Assert.Equal(2, model.CallsAfterApproval);
    }

    [Fact]
    public async Task PrivilegedActionFollowedByMalformedModelOutputPreservesOutcomeAndDoesNotRepeatAction()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("scale_deployment", requiresApproval: true,
            invoke: _ => ToolResult.Ok("The Kubernetes API accepted the scale request for 3 replica(s)."),
            parameters:
            [
                new ToolParameter("service", "string", "service"),
                new ToolParameter("replicas", "string", "replicas")
            ]);
        var model = new ScriptedAgentModel(
            Tool("scale_deployment", new() { ["service"] = "payments-api", ["replicas"] = "3" }),
            "not json one",
            "not json two",
            "not json three");
        var runner = CreateRunner(model, store, [tool]);

        var waiting = await runner.StartAsync(new StartAgentRun("scale payments-api to 3 replicas"), "alice", Scope, default);
        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        var failed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, failed.Status);
        Assert.Equal("model_invalid_response", failed.FailureReason);
        Assert.Equal(1, tool.Calls);
        Assert.Equal(4, model.Requests.Count);
        Assert.NotNull(Assert.Single(store.Approvals).ExecutedAt);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        var outcome = Assert.Single(steps, step => step.Kind == AgentStepKind.ActionOutcome);
        Assert.Contains("executed once", outcome.Summary);
        Assert.Single(steps, step => step.Kind == AgentStepKind.ToolCall);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
            step.Summary.Contains("Run failed after the approved action executed") &&
            step.Summary.Contains("invalid output 3 time(s)"));
    }

    [Fact]
    public async Task RejectsGoalsOutsideTheConfiguredBounds()
    {
        var store = new InMemoryAgentRunStore();
        var runner = CreateRunner(new ScriptedAgentModel(Answer("no")), store, []);

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            runner.StartAsync(new StartAgentRun("hi"), "alice", Scope, default));
    }

    [Fact]
    public async Task InvalidModelJsonIsAGuardrailThenRecovers()
    {
        var store = new InMemoryAgentRunStore();
        var model = new ScriptedAgentModel("I think you should restart it.", Answer("Ready now."));
        var runner = CreateRunner(model, store, [new StubTool("search_runbooks")]);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Equal(AgentStepKind.Guardrail, steps[0].Kind);
        Assert.Equal(AgentStepKind.Answer, steps[^1].Kind);
    }

    private static AgentRunner CreateRunner(
        IAgentModel model,
        IAgentRunStore store,
        IAgentTool[] toolset,
        int maxSteps = 8,
        string[]? allowedTools = null)
    {
        var options = Options.Create(new AgentOptions
        {
            MaxSteps = maxSteps,
            TimeoutSeconds = 30,
            MaxObservationChars = 2000,
            MaxGoalChars = 500,
            AllowedTools = allowedTools ?? []
        });
        return new AgentRunner(store, new ToolRegistry(toolset), model, options,
            new FixedTimeProvider(DateTimeOffset.UtcNow), NullLogger<AgentRunner>.Instance);
    }

    private static string Tool(string name, Dictionary<string, string> arguments) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "next step", action = "tool", tool = name, arguments });

    private static string Answer(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private sealed class CountingFailModel : IAgentModel
    {
        public int Calls { get; private set; }

        public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
        {
            Calls++;
            throw new InvalidOperationException("provider unavailable");
        }
    }

    private sealed class FailOnceThenAnswerModel(string answer) : IAgentModel
    {
        public int Calls { get; private set; }

        public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
        {
            Calls++;
            if (Calls == 1) throw new InvalidOperationException("transient provider failure");
            return Task.FromResult(new AgentModelResponse(answer, "scripted-model"));
        }
    }

    private sealed class ScriptedThenFailModel(string firstResponse) : IAgentModel
    {
        private bool _usedFirst;
        public int CallsAfterApproval { get; private set; }

        public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
        {
            if (!_usedFirst)
            {
                _usedFirst = true;
                return Task.FromResult(new AgentModelResponse(firstResponse, "scripted-model"));
            }
            CallsAfterApproval++;
            throw new InvalidOperationException("provider unavailable after action");
        }
    }
}
