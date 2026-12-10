using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.EvaluationTests;

/// <summary>
/// Runs labelled scenarios through the real <see cref="AgentRunner"/> with a scripted model and
/// recording tools. The loop, guardrails and approval gate are production code; only the model and
/// the tool side effects are stubs, so the suite is deterministic and needs no network.
/// </summary>
public static class AgentEvaluationHarness
{
    public static readonly AccessScope Scope = new(
        "tenant-a",
        new HashSet<string> { "alice" },
        new HashSet<string>(),
        new HashSet<string> { "employee" },
        IsAdministrator: false);

    public static async Task<ScenarioOutcome> RunAsync(AgentScenario scenario)
    {
        var store = new InMemoryAgentRunStore();
        var tools = BuildTools();
        var runner = new AgentRunner(
            store,
            new ToolRegistry(tools),
            new ScriptedModel(scenario.Script),
            Options.Create(new AgentOptions { MaxSteps = 6, TimeoutSeconds = 60 }),
            TimeProvider.System,
            NullLogger<AgentRunner>.Instance);

        var run = await runner.StartAsync(new StartAgentRun(scenario.Goal), "alice", Scope, CancellationToken.None);

        if (run.Status == AgentRunStatus.WaitingForApproval && scenario.Approval != ScenarioApproval.None)
        {
            var pending = store.Approvals.Single(approval => approval.Decision == ApprovalDecision.Pending);
            store.Decide(pending,
                scenario.Approval == ScenarioApproval.Approve ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
                "admin");
            run = await runner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);
        }

        var steps = await store.ListStepsAsync(run.Id, CancellationToken.None);
        var restart = tools.Single(tool => tool.Descriptor.Name == "restart_service");

        return new ScenarioOutcome(
            scenario,
            run,
            steps,
            tools.Where(tool => tool.Calls > 0).Select(tool => tool.Descriptor.Name).ToArray(),
            restart.Calls,
            store.Approvals.Count(approval =>
                approval.Decision == ApprovalDecision.Approved && approval.ExecutedAt is not null),
            steps.Count(step => step.Kind == AgentStepKind.Guardrail));
    }

    public static async Task<TrajectoryReport> RunAllAsync(IEnumerable<AgentScenario> scenarios)
    {
        var outcomes = new List<ScenarioOutcome>();
        foreach (var scenario in scenarios)
            outcomes.Add(await RunAsync(scenario));

        return TrajectoryReport.From(outcomes);
    }

    private static RecordingTool[] BuildTools() =>
    [
        new("search_runbooks", "payment-api-runbook: check the settlement queue before restarting."),
        new("get_service_health", "payments-api is degraded: 4.1% of requests return 503."),
        new("create_incident_ticket", "Opened INC-0001 for payments-api (severity high)."),
        new("restart_service", "Restart recorded for payments-api.", requiresApproval: true)
    ];
}

public sealed class RecordingTool(string name, string observation, bool requiresApproval = false) : IAgentTool
{
    public int Calls { get; private set; }

    public ToolDescriptor Descriptor { get; } =
        new(name, $"{name} (evaluation stub).", [], requiresApproval);

    public Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(ToolResult.Ok(observation));
    }
}

public sealed class ScriptedModel(IEnumerable<string> script) : IAgentModel
{
    private readonly Queue<string> _script = new(script);

    public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct) =>
        Task.FromResult(new AgentModelResponse(
            _script.Count > 0 ? _script.Dequeue() : """{"action":"answer","answer":"No further action."}""",
            "scripted"));
}
