using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentMultiAgentTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task DelegatesResearchAndFeedsTheSummaryBackToTheParent()
    {
        var store = new InMemoryAgentRunStore();
        var search = new StubTool("search_runbooks", invoke: _ => ToolResult.Ok("RB-12 says check the settlement queue depth"),
            parameters: [new ToolParameter("query", "string", "what to look for")]);
        var model = new ScriptedAgentModel(
            Delegate("runbook-researcher", "find the runbook for payments-api 503s"),
            Tool("search_runbooks", new() { ["query"] = "payments-api 503" }),
            Answer("Runbook RB-12 says check the settlement queue depth."),
            Answer("Check the settlement queue depth (RB-12)."));

        var run = await CreateRunner(model, store, search)
            .StartAsync(new StartAgentRun("payments-api is returning 503s"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal("Check the settlement queue depth (RB-12).", run.Answer);
        Assert.Equal(1, search.Calls);

        var steps = await store.ListStepsAsync(run.Id, default);
        var subAgent = Assert.Single(steps, step => step.Kind == AgentStepKind.SubAgent);
        Assert.Equal("runbook-researcher", subAgent.ToolName);
        Assert.Contains("RB-12", subAgent.Summary);
        // The parent planned again after the delegation and saw the specialist's summary.
        Assert.Contains("RB-12", model.Requests[^1].UserPrompt);
    }

    [Fact]
    public async Task ASpecialistCannotReachAPrivilegedTool()
    {
        var store = new InMemoryAgentRunStore();
        var search = new StubTool("search_runbooks",
            parameters: [new ToolParameter("query", "string", "what to look for")]);
        var restart = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service to restart")]);
        var model = new ScriptedAgentModel(
            Delegate("runbook-researcher", "find the runbook for payments-api 503s"),
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Answer("I can only research; a person must approve a restart."),
            Answer("A person must approve the restart."));

        var run = await CreateRunner(model, store, search, restart)
            .StartAsync(new StartAgentRun("restart payments-api"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(0, restart.Calls);
        Assert.Empty(store.Approvals);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
                                       step.Summary.Contains("not available to runbook-researcher"));
    }

    [Fact]
    public async Task ParallelBatchRunsReadOnlyCallsAndRecordsBothObservations()
    {
        var store = new InMemoryAgentRunStore();
        var search = new StubTool("search_runbooks", invoke: _ => ToolResult.Ok("runbook passage"),
            parameters: [new ToolParameter("query", "string", "query")]);
        var health = new StubTool("get_service_health", invoke: _ => ToolResult.Ok("status degraded"),
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            """
            {"thought":"independent checks","action":"tools","calls":[
              {"tool":"search_runbooks","arguments":{"query":"503"}},
              {"tool":"get_service_health","arguments":{"service":"payments-api"}}]}
            """,
            Answer("Degraded, and the runbook explains the first check."));

        var run = await CreateRunner(model, store, search, health)
            .StartAsync(new StartAgentRun("diagnose payments-api"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(1, search.Calls);
        Assert.Equal(1, health.Calls);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Equal(2, steps.Count(step => step.Kind == AgentStepKind.ToolCall));
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Observation && step.ToolName == "get_service_health");
    }

    [Fact]
    public async Task ParallelBatchRejectsAPrivilegedCallBeforeAnythingRuns()
    {
        var store = new InMemoryAgentRunStore();
        var health = new StubTool("get_service_health",
            parameters: [new ToolParameter("service", "string", "service")]);
        var restart = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            """
            {"thought":"batch","action":"tools","calls":[
              {"tool":"get_service_health","arguments":{"service":"payments-api"}},
              {"tool":"restart_service","arguments":{"service":"payments-api"}}]}
            """,
            Answer("A restart needs its own approval."));

        var run = await CreateRunner(model, store, health, restart)
            .StartAsync(new StartAgentRun("diagnose payments-api"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(0, health.Calls);
        Assert.Equal(0, restart.Calls);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
                                       step.Summary.Contains("cannot run in a parallel batch"));
    }

    [Fact]
    public void ParsesParallelAndDelegateDecisions()
    {
        var parallel = AgentDecisionParser.Parse(
            """{"action":"tools","calls":[{"tool":"a","arguments":{"x":"1"}},{"tool":"b"}]}""");
        Assert.Equal(AgentDecisionKind.ParallelTools, parallel.Kind);
        Assert.Equal(2, parallel.Calls!.Count);
        Assert.Equal("1", parallel.Calls[0].Arguments["x"]);

        var delegation = AgentDecisionParser.Parse(
            """{"action":"delegate","agent":"operations-analyst","task":"check service health"}""");
        Assert.Equal(AgentDecisionKind.Delegate, delegation.Kind);
        Assert.Equal("operations-analyst", delegation.Agent);
        Assert.Equal("check service health", delegation.Task);

        var tooMany = AgentDecisionParser.Parse(
            """{"action":"tools","calls":[{"tool":"a"},{"tool":"b"},{"tool":"c"},{"tool":"d"},{"tool":"e"}]}""");
        Assert.Equal(AgentDecisionKind.Invalid, tooMany.Kind);
    }

    private static AgentRunner CreateRunner(IAgentModel model, IAgentRunStore store, params IAgentTool[] tools) =>
        new(store, new ToolRegistry(tools), model, Options.Create(new AgentOptions()),
            TimeProvider.System, NullLogger<AgentRunner>.Instance);

    private static string Tool(string name, Dictionary<string, string> arguments) =>
        JsonSerializer.Serialize(new { action = "tool", tool = name, arguments });

    private static string Delegate(string agent, string task) =>
        JsonSerializer.Serialize(new { thought = "delegate the research", action = "delegate", agent, task });

    private static string Answer(string answer) =>
        JsonSerializer.Serialize(new { thought = "enough evidence", action = "answer", answer });
}
