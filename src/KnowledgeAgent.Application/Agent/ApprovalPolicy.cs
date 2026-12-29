using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// Time bounds for an approval. Unlike <see cref="ToolPolicy"/>, which answers whether a decision
/// still matches the current policy, this answers whether the decision is still fresh enough to act
/// on. The endpoint and the runner both call <see cref="IsExpired"/>: a decision recorded just before
/// the deadline is still re-checked just before the stored call executes.
/// </summary>
public static class ApprovalPolicy
{
    /// <summary>Failure reason for a run that stopped because its approval expired; fits the 64-char column.</summary>
    public const string ExpiredFailureReason = "approval_expired";

    /// <summary>Comment stored on an approval the system expired without a decision.</summary>
    public const string ExpiredComment = "Expired without a decision.";

    /// <summary>Guardrail step text recorded when a run stops because its approval expired.</summary>
    public const string ExpiredMessage =
        "The approval expired before it was executed. The run stopped; start it again if the action is still needed.";

    /// <summary>Failure reason for a run whose approved call is denied by the current policy.</summary>
    public const string DeniedFailureReason = "approval_policy_denied";

    /// <summary>Failure reason for a run whose approval is in an unknown or non-approved state.</summary>
    public const string NotApprovedFailureReason = "approval_not_approved";

    public static bool IsExpired(ApprovalRequest approval, AgentOptions options, DateTimeOffset now) =>
        options.ApprovalExpiryHours > 0 &&
        now > approval.CreatedAt.AddHours(options.ApprovalExpiryHours);
}
