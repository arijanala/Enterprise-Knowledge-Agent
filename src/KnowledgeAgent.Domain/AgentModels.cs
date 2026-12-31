namespace KnowledgeAgent.Domain;

// Values are persisted as integers, so new statuses are appended rather than inserted.
public enum AgentRunStatus { Running, WaitingForApproval, Completed, Failed, Cancelled, Queued }

// Values are persisted as integers, so new kinds are appended rather than inserted.
public enum AgentStepKind { Thought, ToolCall, Observation, Answer, Guardrail, Approval, SubAgent, ActionOutcome }

// Values are persisted as integers, so new decisions are appended rather than inserted.
// Expired and Denied are terminal and, like Rejected, are never executed.
public enum ApprovalDecision { Pending, Approved, Rejected, Expired, Denied }

// Values are persisted as integers, so new states are appended rather than inserted.
// DispatchStarted is never reset to ApprovedNotStarted: a crash after dispatch keeps the operation
// claimed, and recovery can only conclude it as ConfirmedSuccess, KnownFailure or OutcomeUnknown.
public enum ActionExecutionState
{
    ApprovedNotStarted,
    DispatchStarted,
    ConfirmedSuccess,
    KnownFailure,
    OutcomeUnknown
}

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
    string[]? SharedGroups = null,
    /// <summary>The model selected for this run, snapshotted when the run starts.</summary>
    string? Model = null,
    /// <summary>The playbook version and resolved configuration this run started with, snapshotted.</summary>
    Guid? PlaybookId = null,
    string? PlaybookName = null,
    int? PlaybookVersion = null,
    PlaybookSnapshot? Playbook = null,
    /// <summary>
    /// Safe display label captured from the starter's token claims when the run was created.
    /// Display only; <see cref="CreatedBy"/> remains the authoritative subject id.
    /// </summary>
    string? CreatedByDisplayName = null);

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
    string? PolicyFingerprint = null,
    /// <summary>Display label snapshot for the requester; <see cref="RequestedBy"/> stays authoritative.</summary>
    string? RequestedByDisplayName = null,
    /// <summary>Display label snapshot for the decider; <see cref="DecidedBy"/> stays authoritative.</summary>
    string? DecidedByDisplayName = null);

/// <summary>
/// Read-only evidence collected after an ambiguous write. StateObserved means the target state
/// could be read; RequestedStateObserved means the requested desired state was seen, which does
/// not by itself prove the original call succeeded. Ready state stays separate from desired state.
/// </summary>
public sealed record ActionReconciliationEvidence(
    bool StateObserved,
    bool? RequestedStateObserved,
    string Summary,
    string Source,
    DateTimeOffset ObservedAt,
    int? DesiredReplicas = null,
    int? ReadyReplicas = null);

/// <summary>
/// Durable record of one approved privileged operation. Its Id is the stable operation ID and is
/// bound to the run, approval, tool, exact arguments/hash and policy fingerprint. It is created
/// before dispatch, claimed atomically, and never returned to ApprovedNotStarted after dispatch.
/// </summary>
public sealed record ActionRecord(
    Guid Id,
    Guid RunId,
    string TenantId,
    Guid ApprovalId,
    string ToolName,
    string Arguments,
    string ArgumentsHash,
    string PolicyFingerprint,
    ActionExecutionState State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? DispatchStartedAt = null,
    DateTimeOffset? CompletedAt = null,
    string? ResultSummary = null,
    ActionReconciliationEvidence? Reconciliation = null)
{
    /// <summary>Stable operation identifier used for idempotency headers when a target supports them.</summary>
    public string OperationId => Id.ToString("D");
}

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
    DateTimeOffset? ResolvedAt = null,
    /// <summary>Display-only snapshot captured when the ticket was created; never an authorization key.</summary>
    string? CreatedByDisplayName = null,
    /// <summary>Display-only snapshot captured when the ticket was resolved; never an authorization key.</summary>
    string? ResolvedByDisplayName = null);
