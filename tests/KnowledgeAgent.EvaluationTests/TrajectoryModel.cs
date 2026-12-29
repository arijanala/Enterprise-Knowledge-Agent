using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.EvaluationTests;

public enum ScenarioApproval { None, Approve, Reject }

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
    AgentOptions? ResumeOptions = null);

public sealed record ScenarioOutcome(
    AgentScenario Scenario,
    AgentRun Run,
    IReadOnlyList<AgentStep> Steps,
    IReadOnlyList<string> CalledTools,
    int PrivilegedExecutions,
    int ApprovedExecutions,
    int GuardrailSteps)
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
