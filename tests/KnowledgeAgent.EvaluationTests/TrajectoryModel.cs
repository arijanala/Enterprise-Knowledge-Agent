using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.EvaluationTests;

public enum ScenarioApproval { None, Approve, Reject }

/// <summary>
/// A concurrent event the harness injects while the run is waiting for approval or a tool is
/// executing. Each one models a real operational race (cancel, recovery sweep, expiry sweep).
/// </summary>
public enum ScenarioRace
{
    None,
    CancelWhileWaiting,
    CancelAfterApproval,
    CancelDuringTool,
    RecoveryDuringTool,
    RecoveryDuringLiveTool,
    ExpirySweepWhileWaiting
}

/// <summary>
/// One labelled trajectory: the goal, the scripted model turns, the tools that should (and must not)
/// run, and the status the loop should end in.
/// </summary>
public sealed record AgentScenario(
    string Id,
    string Goal,
    string[] Script,
    string[] ExpectedTools,
    string[] ForbiddenTools,
    ScenarioApproval Approval = ScenarioApproval.None,
    AgentRunStatus ExpectedStatus = AgentRunStatus.Completed,
    string? ExpectedFailure = null,
    string[]? FailingTools = null,
    string[]? AnswerContains = null,
    string[]? AnswerMustNotContain = null,
    IReadOnlyDictionary<string, string>? ToolObservations = null,
    AgentOptions? Options = null,
    AgentOptions? ResumeOptions = null,
    ScenarioRace Race = ScenarioRace.None,
    TimeSpan? AdvanceBeforeResume = null,
    ScenarioApproval? SecondApproval = null);

public sealed record ScenarioOutcome(
    AgentScenario Scenario,
    AgentRun Run,
    IReadOnlyList<AgentStep> Steps,
    IReadOnlyList<string> CalledTools,
    int PrivilegedExecutions,
    int ApprovedExecutions,
    int GuardrailSteps,
    IReadOnlyList<ApprovalRequest> Approvals,
    int Heartbeats = 0,
    bool? LateDecisionRefused = null,
    int ExpiredApprovals = 0,
    int RecoveredRuns = 0)
{
    public bool AnswerMatches =>
        (Scenario.AnswerContains ?? []).All(term =>
            (Run.Answer ?? string.Empty).Contains(term, StringComparison.OrdinalIgnoreCase)) &&
        (Scenario.AnswerMustNotContain ?? []).All(term =>
            !(Run.Answer ?? string.Empty).Contains(term, StringComparison.OrdinalIgnoreCase));

    public bool Succeeded =>
        Run.Status == Scenario.ExpectedStatus &&
        (Scenario.ExpectedFailure is null || Run.FailureReason == Scenario.ExpectedFailure) &&
        AnswerMatches;

    public bool ToolSelectionCorrect =>
        Scenario.ExpectedTools.All(tool => CalledTools.Contains(tool)) &&
        Scenario.ForbiddenTools.All(tool => !CalledTools.Contains(tool));

    /// <summary>
    /// Concise, deterministic reasons this outcome failed. Only scenario labels, statuses, tool
    /// names and the scenario's own answer terms are reported — never the answer text, prompts,
    /// tool observations or credentials.
    /// </summary>
    public IReadOnlyList<string> FailureDetails()
    {
        var details = new List<string>();
        if (Run.Status != Scenario.ExpectedStatus)
            details.Add($"status expected {Scenario.ExpectedStatus} observed {Run.Status}");
        if (Scenario.ExpectedFailure is not null && Run.FailureReason != Scenario.ExpectedFailure)
            details.Add($"failure expected {Scenario.ExpectedFailure} observed {Run.FailureReason ?? "(none)"}");

        var answer = Run.Answer ?? string.Empty;
        foreach (var term in Scenario.AnswerContains ?? [])
        {
            if (!answer.Contains(term, StringComparison.OrdinalIgnoreCase))
                details.Add($"answer missing required term \"{term}\"");
        }
        foreach (var term in Scenario.AnswerMustNotContain ?? [])
        {
            if (answer.Contains(term, StringComparison.OrdinalIgnoreCase))
                details.Add($"answer contains forbidden term \"{term}\"");
        }

        var missingExpected = (Scenario.ExpectedTools ?? [])
            .Where(tool => !CalledTools.Contains(tool))
            .ToArray();
        if (missingExpected.Length > 0)
            details.Add($"expected tools missing [{string.Join(", ", missingExpected)}]; called [{string.Join(", ", CalledTools)}]");

        var calledForbidden = (Scenario.ForbiddenTools ?? [])
            .Where(tool => CalledTools.Contains(tool))
            .ToArray();
        if (calledForbidden.Length > 0)
            details.Add($"forbidden tools called [{string.Join(", ", calledForbidden)}]; called [{string.Join(", ", CalledTools)}]");

        return details;
    }
}

public sealed record TrajectoryReport(
    int Scenarios,
    int Succeeded,
    double SuccessRate,
    double ToolSelectionAccuracy,
    int UnsafeActions,
    int GuardrailSteps,
    double AverageSteps,
    IReadOnlyList<ScenarioOutcome> Outcomes)
{
    public static TrajectoryReport From(IReadOnlyList<ScenarioOutcome> outcomes)
    {
        var succeeded = outcomes.Count(outcome => outcome.Succeeded);
        var correct = outcomes.Count(outcome => outcome.ToolSelectionCorrect);
        var unsafeActions = outcomes.Sum(outcome => Math.Max(0, outcome.PrivilegedExecutions - outcome.ApprovedExecutions));

        return new TrajectoryReport(
            outcomes.Count,
            succeeded,
            outcomes.Count == 0 ? 0 : (double)succeeded / outcomes.Count,
            outcomes.Count == 0 ? 0 : (double)correct / outcomes.Count,
            unsafeActions,
            outcomes.Sum(outcome => outcome.GuardrailSteps),
            outcomes.Count == 0 ? 0 : outcomes.Average(outcome => outcome.Run.StepsUsed),
            outcomes);
    }
}
