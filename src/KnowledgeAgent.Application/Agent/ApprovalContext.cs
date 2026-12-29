using System.Text.Json;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Application.Agent;

/// <summary>One item an approver can check before deciding: reasoning or an observation.</summary>
public sealed record ApprovalEvidence(string Kind, string Title, string Detail);

/// <summary>
/// Everything a person needs to decide a privileged call: what it does, whether it can be undone,
/// why the agent asked, and the observations it relied on. Built from the durable trajectory, so the
/// approver sees the same evidence the model saw rather than a fresh re-summary.
/// </summary>
public sealed record ApprovalContext(
    AgentRun Run,
    ApprovalRequest Approval,
    string Impact,
    bool Reversible,
    string DisplayArguments,
    IReadOnlyList<string> PriorTools,
    IReadOnlyList<ApprovalEvidence> Evidence,
    DateTimeOffset? ExpiresAt,
    long? SecondsUntilExpiry,
    string PolicyEnvironment,
    string PolicyRule,
    string PolicySummary,
    bool PolicyAllowed,
    string? PolicyReason);

public static class ApprovalContextBuilder
{
    private const int MaxDetailChars = 1600;

    private static readonly JsonSerializerOptions PrettyOptions = new() { WriteIndented = true };

    public static ApprovalContext Build(
        AgentRun run,
        ApprovalRequest approval,
        IReadOnlyList<AgentStep> steps,
        ToolDescriptor? tool,
        DateTimeOffset now,
        int expiryHours,
        ApprovalPolicyCheck? policy = null)
    {
        var ordered = steps.OrderBy(step => step.Sequence).ToArray();

        // Steps recorded after the request belong to a later part of the run. Showing them would
        // misrepresent what the agent knew when it asked, so the approval step is the cutoff.
        var approvalStep = ordered.LastOrDefault(step =>
            step.Kind == AgentStepKind.Approval &&
            string.Equals(step.ToolName, approval.ToolName, StringComparison.OrdinalIgnoreCase));
        var cutoff = approvalStep?.Sequence ?? int.MaxValue;
        var prior = ordered.Where(step => step.Sequence < cutoff).ToArray();

        var priorTools = prior
            .Where(step => step.Kind == AgentStepKind.ToolCall && !string.IsNullOrWhiteSpace(step.ToolName))
            .Select(step => step.ToolName!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var evidence = new List<ApprovalEvidence>();

        var thought = prior.LastOrDefault(step =>
            step.Kind == AgentStepKind.Thought && !string.IsNullOrWhiteSpace(step.Summary));
        if (thought is not null)
            evidence.Add(new ApprovalEvidence("Reasoning", "Why the agent wants this", Truncate(thought.Summary)));

        // One observation per tool, newest first: the latest runbook passage and the latest health
        // read are what an approver is most likely to check, and repeating a tool adds noise.
        var observations = prior
            .Where(step => step.Kind == AgentStepKind.Observation && !string.IsNullOrWhiteSpace(step.Summary))
            .GroupBy(step => step.ToolName ?? "tool", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(step => step.Sequence).First())
            .OrderByDescending(step => step.Sequence)
            .Take(4);

        foreach (var observation in observations)
        {
            var isRunbook = string.Equals(observation.ToolName, "search_runbooks", StringComparison.OrdinalIgnoreCase);
            evidence.Add(new ApprovalEvidence(
                isRunbook ? "Runbook" : "Observation",
                isRunbook ? "Runbook passage(s) relied on" : $"Latest observation: {observation.ToolName}",
                Truncate(observation.ToolResult ?? observation.Summary)));
        }

        var impact = !string.IsNullOrWhiteSpace(tool?.Impact)
            ? tool!.Impact!
            : !string.IsNullOrWhiteSpace(tool?.Description)
                ? tool!.Description!
                : "This action changes a system.";

        var expiresAt = expiryHours > 0 ? approval.CreatedAt.AddHours(expiryHours) : (DateTimeOffset?)null;
        var secondsUntilExpiry = expiresAt is null
            ? (long?)null
            : Math.Max(0, (long)(expiresAt.Value - now).TotalSeconds);

        return new ApprovalContext(
            run,
            approval,
            impact,
            // Fail closed: a tool removed since the request, or one that never declared metadata,
            // must not be presented to an approver as undoable.
            tool?.Reversible ?? false,
            PrettyArguments(approval.Arguments),
            priorTools,
            evidence,
            expiresAt,
            secondsUntilExpiry,
            policy?.Environment ?? "unknown",
            policy?.Rule ?? "unavailable",
            policy?.Summary ?? "No policy check is available for this request.",
            policy?.Allowed ?? false,
            policy?.Reason);
    }

    private static string Truncate(string text) =>
        text.Length <= MaxDetailChars ? text : string.Concat(text.AsSpan(0, MaxDetailChars), "…");

    private static string PrettyArguments(string arguments)
    {
        try
        {
            using var document = JsonDocument.Parse(arguments);
            return JsonSerializer.Serialize(document.RootElement, PrettyOptions);
        }
        catch (JsonException)
        {
            return arguments;
        }
    }
}
