namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// A read-only specialist the supervisor may delegate research to. Specialists exist so the parent
/// plan stays short: retrieval and health triage each run their own bounded loop, but they can only
/// see tools that never require approval, so delegation can never widen what the agent is allowed
/// to do on its own.
/// </summary>
public sealed record SubAgentDescriptor(string Name, string Description, IReadOnlyList<string> Tools);

public static class SubAgentCatalog
{
    public const string RunbookResearcher = "runbook-researcher";
    public const string OperationsAnalyst = "operations-analyst";

    public static IReadOnlyList<SubAgentDescriptor> Defaults { get; } =
    [
        new(RunbookResearcher,
            "Searches the runbook corpus and reports the passages that answer the question, with document names.",
            ["search_runbooks"]),
        new(OperationsAnalyst,
            "Gathers incident context: health, dependencies, open incidents, recent deployments and logs.",
            ["get_incident_context", "get_service_health", "get_recent_deployments", "get_open_incidents"])
    ];

    public static SubAgentDescriptor? Find(string? name) =>
        string.IsNullOrWhiteSpace(name)
            ? null
            : Defaults.FirstOrDefault(agent => string.Equals(agent.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
}
