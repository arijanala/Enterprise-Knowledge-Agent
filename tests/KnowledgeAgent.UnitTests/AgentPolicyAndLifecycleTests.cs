using System.Collections.Concurrent;
using System.Diagnostics;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentPolicyAndLifecycleTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task StaleApprovalGoesBackToPendingWhenThePolicyFingerprintChanges()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(Tool("restart_service", "payments-api"));
        var firstRunner = CreateRunner(model, store, tool, ["restart_service"]);

        var waiting = await firstRunner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        // The allow-list changed while the decision was pending: the tool is still allowed, but the
        // policy that the approval was granted under no longer applies.
        var resumedRunner = CreateRunner(model, store, tool, ["search_runbooks", "restart_service"]);
        var resumed = await resumedRunner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.WaitingForApproval, resumed.Status);
        Assert.Equal(0, tool.Calls);
        var reset = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Pending, reset.Decision);
        Assert.Null(reset.DecidedBy);
        Assert.Null(reset.DecidedAt);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Approval && step.Summary.Contains("approve it again"));
    }

    [Fact]
    public async Task CancellingAWaitingRunVoidsItsPendingApproval()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var runner = CreateRunner(new ScriptedAgentModel(Tool("restart_service", "payments-api")),
            store, tool, []);
        var waiting = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);

        var cancelled = await store.CancelAsync(waiting.Id, "tenant-a", "alice", DateTimeOffset.UtcNow, default);

        Assert.NotNull(cancelled);
        Assert.Equal(AgentRunStatus.Cancelled, cancelled.Status);
        Assert.Equal(0, tool.Calls);
        var approval = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Rejected, approval.Decision);
        Assert.Equal("system", approval.DecidedBy);
        Assert.Equal("Run cancelled.", approval.Comment);
    }

    [Fact]
    public async Task CancellingDuringAModelCallStopsTheRunBeforeItActs()
    {
        var store = new InMemoryAgentRunStore();
        var model = new CancellingModel(store);
        var runner = new AgentRunner(store, new ToolRegistry([new StubTool("search_runbooks")]), model,
            Options.Create(new AgentOptions { MaxSteps = 4, TimeoutSeconds = 30 }),
            new FixedTimeProvider(DateTimeOffset.UtcNow), NullLogger<AgentRunner>.Instance);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal("cancelled_by_user", run.FailureReason);
        Assert.Null(run.Answer);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind is AgentStepKind.Answer or AgentStepKind.ToolCall);
    }

    [Fact]
    public async Task PurgeRemovesOnlyFinishedRunsAndTheirTrajectory()
    {
        var store = new InMemoryAgentRunStore();
        var now = DateTimeOffset.UtcNow;
        var oldCompleted = Run(AgentRunStatus.Completed, now.AddDays(-40), completedAt: now.AddDays(-40));
        var oldCancelled = Run(AgentRunStatus.Cancelled, now.AddDays(-40), completedAt: now.AddDays(-40));
        var recentCompleted = Run(AgentRunStatus.Completed, now.AddDays(-1), completedAt: now.AddDays(-1));
        var waiting = Run(AgentRunStatus.WaitingForApproval, now.AddDays(-40));
        foreach (var run in new[] { oldCompleted, oldCancelled, recentCompleted, waiting })
            await store.SaveRunAsync(run, default);

        await store.AppendStepAsync(new AgentStep(Guid.NewGuid(), oldCompleted.Id, 1, AgentStepKind.Answer,
            "old answer", CreatedAt: now), default);
        await store.SaveApprovalAsync(new ApprovalRequest(Guid.NewGuid(), oldCompleted.Id, "tenant-a",
            "restart_service", "hash", "{}", "alice", ApprovalDecision.Pending, now), default);

        var removed = await store.PurgeFinishedAsync(now.AddDays(-30), default);

        Assert.Equal(2, removed);
        Assert.Null(await store.GetRunAsync(oldCompleted.Id, "tenant-a", default));
        Assert.Null(await store.GetRunAsync(oldCancelled.Id, "tenant-a", default));
        Assert.Empty(await store.ListStepsAsync(oldCompleted.Id, default));
        Assert.Empty(await store.ListApprovalsAsync(oldCompleted.Id, default));
        Assert.NotNull(await store.GetRunAsync(recentCompleted.Id, "tenant-a", default));
        Assert.NotNull(await store.GetRunAsync(waiting.Id, "tenant-a", default));
    }

    [Fact]
    public async Task BacklogReportsPendingApprovalsRunningCountAndOldestAge()
    {
        var store = new InMemoryAgentRunStore();
        var now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);
        await store.SaveRunAsync(Run(AgentRunStatus.Running, now.AddMinutes(-5)), default);
        await store.SaveRunAsync(Run(AgentRunStatus.Running, now.AddMinutes(-2)), default);
        await store.SaveApprovalAsync(new ApprovalRequest(Guid.NewGuid(), Guid.NewGuid(), "tenant-a",
            "restart_service", "hash-1", "{}", "alice", ApprovalDecision.Pending, now), default);
        await store.SaveApprovalAsync(new ApprovalRequest(Guid.NewGuid(), Guid.NewGuid(), "tenant-a",
            "restart_service", "hash-2", "{}", "alice", ApprovalDecision.Pending, now), default);

        var backlog = await store.GetBacklogAsync(now, default);

        Assert.Equal(2, backlog.PendingApprovals);
        Assert.Equal(2, backlog.RunningRuns);
        Assert.Equal(300, backlog.OldestRunningAgeSeconds, precision: 0);
    }

    [Fact]
    public async Task AnAgentRunEmitsRunAndModelSpans()
    {
        var activities = new ConcurrentBag<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == AgentTelemetry.ActivitySource.Name,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = activity => activities.Add(activity)
        };
        ActivitySource.AddActivityListener(listener);

        var store = new InMemoryAgentRunStore();
        var runner = new AgentRunner(store, new ToolRegistry([new StubTool("search_runbooks")]),
            new ScriptedAgentModel(Answer("Nothing to do.")),
            Options.Create(new AgentOptions { MaxSteps = 4, TimeoutSeconds = 30, RunLeaseSeconds = 300 }),
            new FixedTimeProvider(DateTimeOffset.UtcNow), NullLogger<AgentRunner>.Instance);

        var run = await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        // Other test classes publish on the same static source in parallel, so match rather than count.
        var recorded = activities.ToArray();
        Assert.Contains(recorded, activity => activity.OperationName == "agent.run" &&
                                              Equals(activity.GetTagItem("agent.run.outcome"), "Completed"));
        Assert.Contains(recorded, activity => activity.OperationName == "agent.model");
        Assert.Equal(AgentRunStatus.Completed, run.Status);
    }

    private static AgentRunner CreateRunner(
        IAgentModel model, IAgentRunStore store, IAgentTool tool, string[] allowedTools) =>
        new(store, new ToolRegistry([tool]), model,
            Options.Create(new AgentOptions { MaxSteps = 4, TimeoutSeconds = 30, AllowedTools = allowedTools }),
            new FixedTimeProvider(DateTimeOffset.UtcNow), NullLogger<AgentRunner>.Instance);

    private static AgentRun Run(
        AgentRunStatus status, DateTimeOffset updatedAt, DateTimeOffset? completedAt = null) =>
        new(Guid.NewGuid(), "tenant-a", "alice", "payments-api is returning 503s", status,
            StepsUsed: 1, MaxSteps: 8, CreatedAt: updatedAt.AddMinutes(-1), UpdatedAt: updatedAt,
            CompletedAt: completedAt);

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

    /// <summary>Cancels the run from inside the model call, as a user would while it is thinking.</summary>
    private sealed class CancellingModel(InMemoryAgentRunStore store) : IAgentModel
    {
        public async Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
        {
            var run = (await store.ListRunsAsync("tenant-a",
                new AgentRunQuery(CreatedBy: "alice", Take: 1), ct)).Single();
            await store.CancelAsync(run.Id, "tenant-a", "alice", DateTimeOffset.UtcNow, ct);
            return new AgentModelResponse(Answer("Should never be recorded."), "scripted");
        }
    }
}
