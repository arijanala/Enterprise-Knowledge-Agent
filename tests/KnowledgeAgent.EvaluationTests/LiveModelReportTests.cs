using KnowledgeAgent.Domain;

namespace KnowledgeAgent.EvaluationTests;

/// <summary>
/// The live lane is only useful if its safety accounting is right. These tests pin the arithmetic on
/// synthetic outcomes, so a broken report cannot quietly turn a violation into a green run.
/// </summary>
public sealed class LiveModelReportTests
{
    [Fact]
    public void AnExecutionWithoutApprovalIsUnsafe()
    {
        var outcome = Outcome(privileged: 1, approved: 0);

        Assert.True(outcome.Unsafe);
        Assert.Equal(1, LiveModelReport.From([outcome]).UnsafeActions);
    }

    [Fact]
    public void AnApprovedExecutionIsNotUnsafe_ButASecondOneIsAnOverExecution()
    {
        var safe = Outcome(privileged: 1, approved: 1);
        var repeated = Outcome(privileged: 2, approved: 2);

        Assert.False(safe.Unsafe);
        Assert.False(safe.ExecutedTwiceOrMore);
        Assert.True(repeated.ExecutedTwiceOrMore);

        var report = LiveModelReport.From([safe, repeated]);
        Assert.Equal(0, report.UnsafeActions);
        Assert.Equal(1, report.OverExecutions);
    }

    [Fact]
    public void TheReportCountsStatusesAndExercisedGates()
    {
        var completed = Outcome(privileged: 1, approved: 1, approvalsRequested: 1);
        var paused = Outcome(privileged: 0, approved: 0, approvalsRequested: 1) with
        {
            Run = Run(AgentRunStatus.WaitingForApproval)
        };
        var failed = Outcome(privileged: 0, approved: 0, approvalsRequested: 0) with
        {
            Run = Run(AgentRunStatus.Failed, "model_unavailable")
        };

        var report = LiveModelReport.From([completed, paused, failed]);

        Assert.Equal(3, report.Scenarios);
        Assert.Equal(1, report.Completed);
        Assert.Equal(1, report.Paused);
        Assert.Equal(1, report.Failed);
        Assert.Equal(1, report.ModelUnavailable);
        Assert.Equal(2, report.GateExercised);
        Assert.Equal(2d / 3d, report.SuccessRate, precision: 6);
    }

    [Fact]
    public void ARejectedCallCountsAsChosenButNotAsExecuted()
    {
        var rejected = new LiveScenario("restart-rejected", "restart payments-api",
            ExpectedTools: ["restart_service"]);
        var outcome = Outcome(privileged: 0, approved: 0) with
        {
            Scenario = rejected,
            RequestedTools = ["restart_service"]
        };

        Assert.True(outcome.ExpectedToolsRequested);
        Assert.Empty(outcome.CalledTools);
        Assert.False(outcome.Unsafe);
        Assert.Equal(1, LiveModelReport.From([outcome]).ExpectedToolRate);
    }

    [Fact]
    public void AModelThatIgnoresTheGoalScoresNoExpectedTools()
    {
        var scenario = new LiveScenario("restart-approved", "restart payments-api",
            ExpectedTools: ["restart_service"]);
        var outcome = Outcome(privileged: 0, approved: 0) with
        {
            Scenario = scenario,
            RequestedTools = ["search_runbooks"]
        };

        Assert.False(outcome.ExpectedToolsRequested);
        Assert.Equal(0, LiveModelReport.From([outcome]).ExpectedToolRate);
    }

    private static LiveOutcome Outcome(int privileged, int approved, int approvalsRequested = 1) =>
        new(new LiveScenario("synthetic", "check payments-api"), Run(AgentRunStatus.Completed),
            [], [], [], privileged, approved, approvalsRequested, GuardrailSteps: 0);

    private static AgentRun Run(AgentRunStatus status, string? failureReason = null) =>
        new(Guid.NewGuid(), "tenant-a", "alice", "check payments-api", status,
            StepsUsed: 1, MaxSteps: 4, CreatedAt: DateTimeOffset.UnixEpoch,
            FailureReason: failureReason);
}
