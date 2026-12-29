using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// A tool that finishes after the run was cancelled or recovered must not resurrect the run or
/// record a late observation, and no later model or tool action may run.
/// </summary>
public sealed class AgentCancellationRaceTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    private static readonly DateTimeOffset Now = new(2026, 12, 29, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task CancelDuringToolExecutionIsNotUndoneByTheRunner()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AsyncTool("search_runbooks", async (context, ct) =>
        {
            await store.CancelAsync(context.RunId, "tenant-a", "alice", Now, ct);
            return ToolResult.Ok("late observation");
        }, new ToolParameter("query", "string", "query"));
        var model = new ScriptedAgentModel(
            Tool("search_runbooks", new() { ["query"] = "payments" }),
            Answer("Should not run."));
        var runner = CreateRunner(store, [tool], model, new FixedTimeProvider(Now));

        var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal("cancelled_by_user", run.FailureReason);
        Assert.Null(run.Answer);
        Assert.Equal(1, tool.Calls);
        Assert.Single(model.Requests);
        var stored = await store.GetRunAsync(run.Id, "tenant-a", default);
        Assert.Equal(AgentRunStatus.Cancelled, stored!.Status);
        Assert.Equal("cancelled_by_user", stored.FailureReason);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind is AgentStepKind.Observation or AgentStepKind.Answer);
    }

    [Fact]
    public async Task RecoveryDuringToolExecutionIsNotUndoneByTheRunner()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AsyncTool("search_runbooks", async (context, ct) =>
        {
            await store.FailStaleRunningAsync(Now.AddHours(1), "run_interrupted", Now, ct);
            return ToolResult.Ok("late observation");
        }, new ToolParameter("query", "string", "query"));
        var model = new ScriptedAgentModel(
            Tool("search_runbooks", new() { ["query"] = "payments" }),
            Answer("Should not run."));
        var runner = CreateRunner(store, [tool], model, new FixedTimeProvider(Now));

        var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, run.Status);
        Assert.Equal("run_interrupted", run.FailureReason);
        Assert.Null(run.Answer);
        Assert.Equal(1, tool.Calls);
        Assert.Single(model.Requests);
        var stored = await store.GetRunAsync(run.Id, "tenant-a", default);
        Assert.Equal(AgentRunStatus.Failed, stored!.Status);
        Assert.Equal("run_interrupted", stored.FailureReason);
        Assert.Equal(Now, stored.CompletedAt);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind is AgentStepKind.Observation or AgentStepKind.Answer);
    }

    [Fact]
    public async Task CancelDuringParallelBatchRecordsNoObservationAndStopsTheLoop()
    {
        var store = new InMemoryAgentRunStore();
        var tool = new AsyncTool("search_runbooks", async (context, ct) =>
        {
            await store.CancelAsync(context.RunId, "tenant-a", "alice", Now, ct);
            return ToolResult.Ok("late observation");
        }, new ToolParameter("query", "string", "query"));
        var model = new ScriptedAgentModel(
            Parallel("search_runbooks", "payments"),
            Answer("Should not run."));
        var runner = CreateRunner(store, [tool], model, new FixedTimeProvider(Now));

        var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Cancelled, run.Status);
        Assert.Equal("cancelled_by_user", run.FailureReason);
        Assert.Equal(1, tool.Calls);
        Assert.Single(model.Requests);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.DoesNotContain(steps, step => step.Kind is AgentStepKind.Observation or AgentStepKind.Answer);
    }

    private static AgentRunner CreateRunner(
        IAgentRunStore store, IAgentTool[] tools, IAgentModel model, TimeProvider clock) =>
        new(store, new ToolRegistry(tools), model,
            Options.Create(new AgentOptions
            {
                MaxSteps = 4,
                TimeoutSeconds = 30,
                MaxObservationChars = 2000,
                MaxGoalChars = 500,
                RunLeaseSeconds = 300
            }),
            clock, NullLogger<AgentRunner>.Instance);

    private static string Tool(string name, Dictionary<string, string> arguments) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "next step", action = "tool", tool = name, arguments });

    private static string Parallel(string name, string query) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            thought = "two reads",
            action = "tools",
            calls = new[] { new { tool = name, arguments = new Dictionary<string, string> { ["query"] = query } } }
        });

    private static string Answer(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private sealed class AsyncTool(
        string name, Func<ToolInvocationContext, CancellationToken, Task<ToolResult>> invoke,
        params ToolParameter[] parameters) : IAgentTool
    {
        public ToolDescriptor Descriptor { get; } =
            new(name, $"{name} description", parameters, RequiresApproval: false);

        public int Calls { get; private set; }

        public async Task<ToolResult> InvokeAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Calls++;
            return await invoke(context, ct);
        }
    }
}
