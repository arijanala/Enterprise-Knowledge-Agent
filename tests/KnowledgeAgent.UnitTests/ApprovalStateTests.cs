using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// Execution requires an explicit Approved decision. Pending, rejected, denied, expired and unknown
/// states must never reach the stored tool call.
/// </summary>
public sealed class ApprovalStateTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task PendingApprovalKeepsTheRunWaitingAndNeverCallsTheTool()
    {
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool, Tool("restart_service", "payments-api"));
        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);

        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.WaitingForApproval, resumed.Status);
        Assert.Equal(0, tool.Calls);
        var stored = await store.GetRunAsync(waiting.Id, "tenant-a", default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, stored!.Status);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ToolCall);
    }

    [Fact]
    public async Task DeniedApprovalNeverCallsTheToolDuringResume()
    {
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool,
            Tool("restart_service", "payments-api"), Answer("The restart is blocked by policy."));
        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Denied, "policy");

        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, resumed.Status);
        Assert.Equal(0, tool.Calls);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("denied"));
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ToolCall);
    }

    [Fact]
    public async Task DeniedApprovalIsAlsoBlockedWhenTheModelRepeatsTheCall()
    {
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool,
            Tool("restart_service", "payments-api"),
            Tool("restart_service", "payments-api"),
            Answer("The restart is blocked by policy."));
        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Denied, "policy");

        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, resumed.Status);
        Assert.Equal(0, tool.Calls);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ToolCall);
    }

    [Fact]
    public async Task ExpiredApprovalFailsTheRunAndNeverCallsTheTool()
    {
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool, Tool("restart_service", "payments-api"));
        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Expired, "system");

        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, resumed.Status);
        Assert.Equal(ApprovalPolicy.ExpiredFailureReason, resumed.FailureReason);
        Assert.Equal(0, tool.Calls);
    }

    [Fact]
    public async Task UnknownApprovalStateFailsTheRunAndNeverCallsTheTool()
    {
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var runner = CreateRunner(store, tool, Tool("restart_service", "payments-api"));
        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        store.Decide(Assert.Single(store.Approvals), (ApprovalDecision)99, "admin");

        var resumed = await runner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, resumed.Status);
        Assert.Equal(ApprovalPolicy.NotApprovedFailureReason, resumed.FailureReason);
        Assert.Equal(0, tool.Calls);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind == AgentStepKind.ToolCall);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("not approved"));
    }

    private static StubTool RestartTool() =>
        new("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);

    private static AgentRunner CreateRunner(
        IAgentRunStore store, IAgentTool tool, params string[] responses) =>
        new(store, new ToolRegistry([tool]), new ScriptedAgentModel(responses),
            Options.Create(new AgentOptions { MaxSteps = 4, TimeoutSeconds = 30, ApprovalExpiryHours = 72 }),
            new FixedTimeProvider(DateTimeOffset.UtcNow), NullLogger<AgentRunner>.Instance);

    private static string Tool(string name, string service) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            thought = "restart it",
            action = "tool",
            tool = name,
            arguments = new Dictionary<string, string> { ["service"] = service }
        });

    private static string Answer(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });
}
