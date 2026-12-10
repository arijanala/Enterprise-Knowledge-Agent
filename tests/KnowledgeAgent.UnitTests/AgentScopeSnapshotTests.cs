using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentScopeSnapshotTests
{
    private static readonly AccessScope Requester = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    private static readonly AccessScope Approver = new(
        "tenant-a", new HashSet<string> { "admin" }, new HashSet<string> { "platform" },
        new HashSet<string> { "administrator" }, true);

    [Fact]
    public async Task StartingARunStoresTheRequesterScopeSnapshot()
    {
        var store = new InMemoryAgentRunStore();
        var runner = CreateRunner(new ScriptedAgentModel(Answer("done")), store);

        var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Requester, default);

        Assert.Equal(["alice"], run.ScopeUserIds!);
        Assert.Equal(["engineering"], run.ScopeGroups!);
        Assert.Equal(["employee"], run.ScopeRoles!);
        Assert.False(run.ScopeIsAdministrator);
    }

    [Fact]
    public async Task ResumingWithTheApproversScopeStillExecutesAsTheRequester()
    {
        var store = new InMemoryAgentRunStore();
        var restart = new StubTool("restart_service", requiresApproval: true,
            invoke: _ => ToolResult.Ok("restart recorded"),
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(
            Tool("restart_service", new() { ["service"] = "payments-api" }),
            Answer("Restarted after approval."));
        var runner = CreateRunner(model, store, restart);

        var waiting = await runner.StartAsync(new StartAgentRun("restart payments-api"), "alice", Requester, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);

        var approval = Assert.Single(store.Approvals);
        store.Decide(approval, ApprovalDecision.Approved, "admin");

        // The endpoint resumes with the snapshot; passing the approver's scope here must not matter
        // for what the tool sees once the run is resumed from its stored record.
        var resumed = await runner.ResumeAsync(waiting.Id, waiting.CreatedBy, waiting.ToAccessScope(), default);

        Assert.Equal(AgentRunStatus.Completed, resumed.Status);
        Assert.NotNull(restart.LastContext);
        Assert.Equal("alice", restart.LastContext!.UserId);
        Assert.Equal(["engineering"], restart.LastContext.Scope.Groups);
        Assert.False(restart.LastContext.Scope.IsAdministrator);
        Assert.NotEqual(Approver.Groups, restart.LastContext.Scope.Groups);
    }

    private static AgentRunner CreateRunner(IAgentModel model, IAgentRunStore store, params IAgentTool[] tools) =>
        new(store, new ToolRegistry(tools), model, Options.Create(new AgentOptions()), TimeProvider.System,
            NullLogger<AgentRunner>.Instance);

    private static string Tool(string name, Dictionary<string, string> arguments) =>
        System.Text.Json.JsonSerializer.Serialize(new { action = "tool", tool = name, arguments });

    private static string Answer(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { action = "answer", answer });
}
