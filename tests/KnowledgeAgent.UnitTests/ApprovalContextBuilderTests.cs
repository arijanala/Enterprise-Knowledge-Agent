using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// The inbox is only as good as what the approver can see. These tests pin the projection: the goal,
/// the impact, the reversibility, and the evidence the agent actually saw before it asked — and
/// nothing it saw afterwards.
/// </summary>
public sealed class ApprovalContextBuilderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void BuildsThePayloadFromTheTrajectoryBeforeTheRequest()
    {
        var run = Run();
        var approval = Approval(run.Id, Now.AddMinutes(-2),
            """{"service":"payments-api","reason":"503s"}""");
        AgentStep[] steps =
        [
            Step(run.Id, 1, AgentStepKind.Thought, "The service is degraded; find the runbook first."),
            Step(run.Id, 2, AgentStepKind.ToolCall, "Calling search_runbooks.", "search_runbooks"),
            Step(run.Id, 3, AgentStepKind.Observation, "obs", "search_runbooks",
                toolResult: "[1] payment-api.md (chunk 0): Restart only after the settlement queue drains."),
            Step(run.Id, 4, AgentStepKind.ToolCall, "Calling get_service_health.", "get_service_health"),
            Step(run.Id, 5, AgentStepKind.Observation, "obs", "get_service_health",
                toolResult: "payments-api degraded, 503 rate elevated."),
            Step(run.Id, 6, AgentStepKind.Approval, "Approval requested for 'restart_service'.",
                "restart_service", """{"service":"payments-api","reason":"503s"}"""),
            // After the request: must not appear as evidence for this decision.
            Step(run.Id, 7, AgentStepKind.Observation, "obs", "restart_service",
                toolResult: "restart recorded later")
        ];
        var tool = new ToolDescriptor("restart_service", "Restart a service.", [], true,
            "Restarts the service. In-flight requests are dropped.", Reversible: false);

        var context = ApprovalContextBuilder.Build(run, approval, steps, tool, Now, 72);

        Assert.Equal("Restarts the service. In-flight requests are dropped.", context.Impact);
        Assert.False(context.Reversible);
        Assert.Equal(approval.CreatedAt.AddHours(72), context.ExpiresAt);
        Assert.InRange(context.SecondsUntilExpiry!.Value, 1, 72 * 3600);

        Assert.Equal(new[] { "search_runbooks", "get_service_health" }, context.PriorTools);

        Assert.Collection(context.Evidence,
            item =>
            {
                Assert.Equal("Reasoning", item.Kind);
                Assert.Contains("runbook", item.Detail);
            },
            item =>
            {
                Assert.Equal("Latest observation: get_service_health", item.Title);
                Assert.Contains("503", item.Detail);
            },
            item =>
            {
                Assert.Equal("Runbook passage(s) relied on", item.Title);
                Assert.Contains("settlement queue", item.Detail);
            });

        Assert.DoesNotContain(context.Evidence, item => item.Detail.Contains("recorded later"));
        Assert.Contains('\n', context.DisplayArguments);
    }

    [Fact]
    public void FallsBackToTheDescriptionAndStaysReversible()
    {
        var run = Run();
        var approval = Approval(run.Id, Now, """{"service":"payments-api"}""");
        var tool = new ToolDescriptor("restart_service", "Restart a service.", [], true);

        var context = ApprovalContextBuilder.Build(run, approval, [], tool, Now, 72);

        Assert.Equal("Restart a service.", context.Impact);
        Assert.True(context.Reversible);
        Assert.Empty(context.Evidence);
        Assert.Empty(context.PriorTools);
    }

    [Fact]
    public void HandlesAMissingToolMalformedArgumentsAndDisabledExpiry()
    {
        var run = Run();
        var approval = Approval(run.Id, Now, "not json");

        var context = ApprovalContextBuilder.Build(run, approval, [], tool: null, Now, expiryHours: 0);

        Assert.Equal("This action changes a system.", context.Impact);
        // A tool removed since the request cannot be shown to an approver as undoable.
        Assert.False(context.Reversible);
        Assert.Equal("not json", context.DisplayArguments);
        Assert.Null(context.ExpiresAt);
        Assert.Null(context.SecondsUntilExpiry);
    }

    [Fact]
    public void IncludesTheMatchingPolicyEnvironmentAndLimits()
    {
        var run = Run();
        var approval = Approval(run.Id, Now, """{"service":"payments-api"}""");
        var validation = new ApprovalPolicyCheck(true, true, "restart_service", "production",
            "ApprovalRules[0]", "Rule ApprovalRules[0] (environment production): approval required for 'restart_service'; no extra limits.");

        var context = ApprovalContextBuilder.Build(run, approval, [],
            new ToolDescriptor("restart_service", "Restart a service.", [], true), Now, 72, validation);

        Assert.True(context.PolicyAllowed);
        Assert.Equal("production", context.PolicyEnvironment);
        Assert.Equal("ApprovalRules[0]", context.PolicyRule);
        Assert.Contains("no extra limits", context.PolicySummary);
        Assert.Null(context.PolicyReason);

        var denied = ApprovalContextBuilder.Build(run, approval, [], tool: null, Now, 72, policy: null);
        Assert.False(denied.PolicyAllowed);
        Assert.Equal("unavailable", denied.PolicyRule);
    }

    private static AgentRun Run() =>
        new(Guid.NewGuid(), "tenant-a", "alice", "payments-api is returning 503s",
            AgentRunStatus.WaitingForApproval, StepsUsed: 3, MaxSteps: 8,
            CreatedAt: Now.AddMinutes(-10), UpdatedAt: Now.AddMinutes(-2));

    private static ApprovalRequest Approval(Guid runId, DateTimeOffset createdAt, string arguments) =>
        new(Guid.NewGuid(), runId, "tenant-a", "restart_service", "hash", arguments, "alice",
            ApprovalDecision.Pending, createdAt);

    private static AgentStep Step(
        Guid runId, int sequence, AgentStepKind kind, string summary,
        string? toolName = null, string? toolArguments = null, string? toolResult = null) =>
        new(Guid.NewGuid(), runId, sequence, kind, summary, toolName, toolArguments, toolResult,
            Now.AddMinutes(sequence));
}
