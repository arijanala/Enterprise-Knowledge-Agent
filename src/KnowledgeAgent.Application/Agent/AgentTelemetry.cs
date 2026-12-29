using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// OpenTelemetry instruments for the agent loop. Tags stay low-cardinality and non-sensitive
/// (outcome, failure reason, tool, decision); the run id, tenant, user, goal, arguments and
/// observations are deliberately never labels, so series stay bounded and contain no user data.
/// </summary>
public static class AgentTelemetry
{
    public static readonly Meter Meter = new("KnowledgeAgent.Agent", "1.0.0");

    public static readonly Counter<long> RunsStarted = Meter.CreateCounter<long>(
        "agent.runs.started", description: "Agent runs started");

    public static readonly Counter<long> RunsFinished = Meter.CreateCounter<long>(
        "agent.runs.finished", description: "Agent driving calls that stopped, by outcome and failure reason");

    public static readonly Histogram<double> ExecutionDuration = Meter.CreateHistogram<double>(
        "agent.execution.duration", "s", "Duration of one agent driving call (start or resume)");

    public static readonly Histogram<int> RunSteps = Meter.CreateHistogram<int>(
        "agent.run.steps", description: "Decisions consumed when a driving call stops");

    public static readonly Counter<long> ModelCalls = Meter.CreateCounter<long>(
        "agent.model.calls", description: "Planning model calls by outcome");

    public static readonly Histogram<double> ModelDuration = Meter.CreateHistogram<double>(
        "agent.model.duration", "s", "Planning model call duration");

    public static readonly Counter<long> Guardrails = Meter.CreateCounter<long>(
        "agent.guardrails", description: "Rejected model actions by reason");

    public static readonly Counter<long> ToolCalls = Meter.CreateCounter<long>(
        "agent.tool.calls", description: "Tool invocations by tool and outcome");

    public static readonly Histogram<double> ToolDuration = Meter.CreateHistogram<double>(
        "agent.tool.duration", "s", "Tool invocation duration");

    public static readonly Counter<long> ApprovalsRequested = Meter.CreateCounter<long>(
        "agent.approvals.requested", description: "Privileged calls that opened an approval");

    public static readonly Counter<long> ApprovalsDecided = Meter.CreateCounter<long>(
        "agent.approvals.decided", description: "Human approval decisions by decision");

    public static readonly Histogram<double> ApprovalDecisionDuration = Meter.CreateHistogram<double>(
        "agent.approval.decision.duration", "s", "Time from approval request to human decision");

    public static readonly Counter<long> ApprovalsExpired = Meter.CreateCounter<long>(
        "agent.approvals.expired", description: "Approvals that expired without being executed");

    public static readonly Counter<long> RunsRecovered = Meter.CreateCounter<long>(
        "agent.runs.recovered", description: "Runs failed by the recovery sweep because their host stopped updating them");

    public static readonly Counter<long> Delegations = Meter.CreateCounter<long>(
        "agent.delegations", description: "Read-only specialist delegations by specialist");

    public static readonly Counter<long> IntegrationCalls = Meter.CreateCounter<long>(
        "agent.integration.calls", description: "Outbound integration attempts by provider, operation, outcome and reason");

    public static IntegrationEnabledState Integrations { get; } = new();

    public static readonly ObservableGauge<long> IntegrationEnabled = Meter.CreateObservableGauge(
        "agent.integration.enabled", () => Integrations.Snapshot(),
        description: "Configured optional integrations by provider: 1 enabled, 0 disabled");

    public static readonly ActivitySource ActivitySource = new("KnowledgeAgent.Agent", "1.0.0");

    /// <summary>Latest backlog snapshot; the gauge callbacks read it and a worker refreshes it.</summary>
    public static AgentBacklogMetricState Backlog { get; } = new();

    public static readonly ObservableGauge<long> PendingApprovals = Meter.CreateObservableGauge(
        "agent.approvals.pending", () => Backlog.PendingApprovals,
        description: "Privileged tool calls waiting for a human decision across all tenants");

    public static readonly ObservableGauge<long> RunningRuns = Meter.CreateObservableGauge(
        "agent.runs.running", () => Backlog.RunningRuns, description: "Agent runs currently in progress");

    public static readonly ObservableGauge<double> OldestRunningAge = Meter.CreateObservableGauge(
        "agent.runs.running.age", () => Backlog.OldestRunningAgeSeconds, "s",
        "Age of the run that has gone longest without progress");

    public static readonly ObservableGauge<double> OldestPendingApprovalAge = Meter.CreateObservableGauge(
        "agent.approvals.pending.age", () => Backlog.OldestPendingApprovalAgeSeconds, "s",
        "Age of the pending approval that has waited longest");
}

/// <summary>Thread-safe enabled/disabled state for optional integrations, published at startup.</summary>
public sealed class IntegrationEnabledState
{
    private readonly ConcurrentDictionary<string, long> _values = new(StringComparer.Ordinal);

    public void Set(string provider, bool enabled) => _values[provider] = enabled ? 1 : 0;

    public IEnumerable<Measurement<long>> Snapshot() =>
        _values.Select(pair => new Measurement<long>(
            pair.Value, new KeyValuePair<string, object?>("provider", pair.Key))).ToArray();
}

/// <summary>Thread-safe snapshot behind the observable gauges; updated by the API backlog worker.</summary>
public sealed class AgentBacklogMetricState
{
    private long _pendingApprovals;
    private long _runningRuns;
    private double _oldestRunningAgeSeconds;
    private double _oldestPendingApprovalAgeSeconds;

    public long PendingApprovals => Interlocked.Read(ref _pendingApprovals);
    public long RunningRuns => Interlocked.Read(ref _runningRuns);
    public double OldestRunningAgeSeconds => Volatile.Read(ref _oldestRunningAgeSeconds);
    public double OldestPendingApprovalAgeSeconds => Volatile.Read(ref _oldestPendingApprovalAgeSeconds);

    public void Update(AgentBacklog backlog)
    {
        Interlocked.Exchange(ref _pendingApprovals, backlog.PendingApprovals);
        Interlocked.Exchange(ref _runningRuns, backlog.RunningRuns);
        Volatile.Write(ref _oldestRunningAgeSeconds, backlog.OldestRunningAgeSeconds);
        Volatile.Write(ref _oldestPendingApprovalAgeSeconds, backlog.OldestPendingApprovalAgeSeconds);
    }
}
