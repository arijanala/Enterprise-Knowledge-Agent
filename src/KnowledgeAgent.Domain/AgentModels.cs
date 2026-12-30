namespace KnowledgeAgent.Domain;

// Values are persisted as integers, so new statuses are appended rather than inserted.
public enum AgentRunStatus { Running, WaitingForApproval, Completed, Failed, Cancelled, Queued }

// Values are persisted as integers, so new kinds are appended rather than inserted.
public enum AgentStepKind { Thought, ToolCall, Observation, Answer, Guardrail, Approval, SubAgent, ActionOutcome }

// Values are persisted as integers, so new decisions are appended rather than inserted.
// Expired and Denied are terminal and, like Rejected, are never executed.
public enum ApprovalDecision { Pending, Approved, Rejected, Expired, Denied }

/// <summary>
/// One bounded attempt to reach a goal. A run is tenant-scoped and always attributable to the user
/// who started it; steps and approvals hang off it and are deleted with it.
/// </summary>
public sealed record AgentRun(
    Guid Id,
    string TenantId,
    string CreatedBy,
    string Goal,
    AgentRunStatus Status,
    int StepsUsed,
    int MaxSteps,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? Answer = null,
    string? FailureReason = null,
    /// <summary>
    /// Snapshot of the caller's ACL principals, taken when a run is queued. Background execution
    /// must never widen the scope the caller had when they asked for the run, and it must not need
    /// the token again to reproduce it.
    /// </summary>
    string[]? ScopeUserIds = null,
    string[]? ScopeGroups = null,
    string[]? ScopeRoles = null,
    bool ScopeIsAdministrator = false,
    /// <summary>
    /// Teams (token groups) the owner shared this run with. Members of those groups in the same
    /// tenant may read the run and its trajectory; they cannot cancel it or decide approvals.
    /// </summary>
    string[]? SharedGroups = null);

public static class AgentRunScope
{
    public static AccessScope ToAccessScope(this AgentRun run) => new(
        run.TenantId,
        new HashSet<string>(run.ScopeUserIds ?? [], StringComparer.Ordinal),
        new HashSet<string>(run.ScopeGroups ?? [], StringComparer.Ordinal),
        new HashSet<string>(run.ScopeRoles ?? [], StringComparer.Ordinal),
        run.ScopeIsAdministrator);
}

/// <summary>
/// One entry in the run trajectory. Sequence is dense per run so the timeline renders in order.
/// </summary>
public sealed record AgentStep(
    Guid Id,
    Guid RunId,
    int Sequence,
    AgentStepKind Kind,
    string Summary,
    string? ToolName = null,
    string? ToolArguments = null,
    string? ToolResult = null,
    DateTimeOffset CreatedAt = default);

/// <summary>
/// A privileged tool call waiting for a human. The arguments hash binds the approval to the exact
/// invocation, so approving one restart does not authorize a different one.
/// </summary>
public sealed record ApprovalRequest(
    Guid Id,
    Guid RunId,
    string TenantId,
    string ToolName,
    string ArgumentsHash,
    string Arguments,
    string RequestedBy,
    ApprovalDecision Decision,
    DateTimeOffset CreatedAt,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAt = null,
    string? Comment = null,
    DateTimeOffset? ExecutedAt = null,
    /// <summary>
    /// Fingerprint of the tool's approval policy when this request was created. A decision is only
    /// executed while the tool still has the same name, approval requirement and allow-list state.
    /// </summary>
    string? PolicyFingerprint = null);

public sealed record ServiceHealth(
    string TenantId,
    string Name,
    string Status,
    string Summary,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastRestartAt = null,
    /// <summary>Optional dependency status reported by a live health source; never stored.</summary>
    IReadOnlyList<ServiceDependency>? Dependencies = null,
    /// <summary>Where this reading came from when it is not the stored catalog.</summary>
    string? Source = null,
    /// <summary>True when the live reading is older than the configured freshness window.</summary>
    bool Stale = false);

public sealed record ServiceDependency(string Name, string Status, string? Summary = null);

public sealed record IncidentTicket(
    Guid Id,
    string TenantId,
    string Reference,
    string Service,
    string Severity,
    string Summary,
    string Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? ResolvedBy = null,
    DateTimeOffset? ResolvedAt = null);
