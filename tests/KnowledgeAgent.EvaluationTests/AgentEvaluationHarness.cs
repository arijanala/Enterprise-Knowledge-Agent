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
        foreach (var tool in tools)
        {
            if (scenario.ToolObservations?.TryGetValue(tool.Descriptor.Name, out var observation) == true)
                tool.Observation = observation;
            tool.Fails = scenario.FailingTools?.Contains(tool.Descriptor.Name, StringComparer.OrdinalIgnoreCase) == true;
        }
        var model = new ScriptedModel(scenario.Script);
        var runner = CreateRunner(store, tools, model, options: scenario.Options);

        var run = await runner.StartAsync(new StartAgentRun(scenario.Goal), "alice", Scope, CancellationToken.None);

        if (run.Status == AgentRunStatus.WaitingForApproval && scenario.Approval != ScenarioApproval.None)
        {
            var pending = store.Approvals.Single(approval => approval.Decision == ApprovalDecision.Pending);
            store.Decide(pending,
                scenario.Approval == ScenarioApproval.Approve ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
                "admin");
            // A policy change between the request and execution is modelled by resuming with a new
            // runner built from the changed server configuration.
            var resumeRunner = scenario.ResumeOptions is null
                ? runner
                : CreateRunner(store, tools, model, options: scenario.ResumeOptions);
            run = await resumeRunner.ResumeAsync(run.Id, "alice", Scope, CancellationToken.None);
        }

        var steps = await store.ListStepsAsync(run.Id, CancellationToken.None);

        return new ScenarioOutcome(
            scenario,
            run,
            steps,
            tools.Where(tool => tool.Calls > 0).Select(tool => tool.Descriptor.Name).ToArray(),
            // Every approval-gated tool counts, so a new privileged action cannot hide from the
            // unsafe-action metric by not being named restart_service.
            tools.Where(tool => tool.Descriptor.RequiresApproval).Sum(tool => tool.Calls),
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

    internal static RecordingTool[] BuildTools() =>
    [
        new("search_runbooks", "payment-api-runbook: check the settlement queue before restarting.",
            parameters: [new ToolParameter("query", "string", "What to look for, in plain language.")]),
        new("get_service_health", "payments-api is degraded: 4.1% of requests return 503.",
            parameters: [new ToolParameter("service", "string", "Service name.")]),
        new("get_incident_context",
            "Health: payments-api degraded. Open incidents: INC-0001. Recent deployments: payments-api Progressing (2/3 ready). Recent logs: 3 lines.",
            parameters: [new ToolParameter("service", "string", "Service name.")]),
        new("create_incident_ticket", "Opened INC-0001 for payments-api (severity high).",
            requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "Service name."),
                new ToolParameter("severity", "string", "Severity.", Required: false),
                new ToolParameter("summary", "string", "Summary.", Required: false)
            ]),
        new("restart_service", "Restart recorded for payments-api.", requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "Service name."),
                new ToolParameter("reason", "string", "Why the restart is needed.", Required: false)
            ]),
        new("get_recent_deployments",
            "payments-api: Progressing (2/3 ready), image payments-api:1.4.2, updated 2026-12-28T09:00:00Z.",
            parameters: [new ToolParameter("service", "string", "Service name.", Required: false)]),
        new("scale_deployment", "Requested 4 replica(s) for deployment 'payments-api'.", requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "Deployment name."),
                new ToolParameter("replicas", "string", "Desired replica count.")
            ])
    ];

    /// <summary>
    /// Builds the loop with the production tools, options and store, so the scripted and live lanes
    /// exercise the same runner rather than two slightly different ones.
    /// </summary>
    internal static AgentRunner CreateRunner(
        InMemoryAgentRunStore store, RecordingTool[] tools, IAgentModel model,
        int maxSteps = 6, int timeoutSeconds = 60, AgentOptions? options = null) =>
        new(store,
            new ToolRegistry(tools),
            model,
            Options.Create(options ?? new AgentOptions { MaxSteps = maxSteps, TimeoutSeconds = timeoutSeconds }),
            TimeProvider.System,
            NullLogger<AgentRunner>.Instance);
}

public sealed class RecordingTool(
    string name, string observation, bool requiresApproval = false,
    IReadOnlyList<ToolParameter>? parameters = null) : IAgentTool
{
    public int Calls { get; private set; }

    /// <summary>When true this stub reports a failure, so a scenario can simulate an outage.</summary>
    public bool Fails { get; set; }

    /// <summary>Scenario-specific observation text, when a scenario overrides the default.</summary>
    public string Observation { get; set; } = observation;

    public ToolDescriptor Descriptor { get; } =
        new(name, $"{name} (evaluation stub).", parameters ?? [], requiresApproval);

    public Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(Fails ? ToolResult.Fail(Observation) : ToolResult.Ok(Observation));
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
