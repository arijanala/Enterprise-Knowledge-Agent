using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Application.Agent;

// ---------------------------------------------------------------- tools

public sealed record ToolParameter(string Name, string Type, string Description, bool Required = true);

/// <summary>
/// A tool as the model and the approval gate see it. <see cref="Impact"/> and <see cref="Reversible"/>
/// exist for the person deciding a privileged call: an approver needs to know what changes and
/// whether it can be undone, not only the tool name and arguments.
/// </summary>
public sealed record ToolDescriptor(
    string Name,
    string Description,
    IReadOnlyList<ToolParameter> Parameters,
    bool RequiresApproval,
    string? Impact = null,
    bool Reversible = true);

/// <summary>
/// Everything a tool may know about the caller. Values come from the validated JWT only. OperationId
/// is the stable action ID for an approved privileged call, so an adapter can pass it as an
/// idempotency or correlation key when the downstream service supports one.
/// </summary>
public sealed record ToolInvocationContext(
    string TenantId, string UserId, AccessScope Scope, Guid RunId, string? OperationId = null,
    string? UserDisplayName = null);

/// <summary>
/// Outcome of one tool call. OutcomeUnknown means the request may have reached the downstream
/// system and taken effect, but no definite success or failure was observed. It is never treated
/// as success and never retried automatically.
/// </summary>
public sealed record ToolResult(bool Succeeded, string Observation, bool OutcomeUnknown = false)
{
    public static ToolResult Ok(string observation) => new(true, observation);
    public static ToolResult Fail(string observation) => new(false, observation);
    public static ToolResult Unknown(string observation) => new(false, observation, OutcomeUnknown: true);
}

/// <summary>
/// Optional contract for tools that can safely reconcile an ambiguous privileged action with a
/// read-only check. Implementations must never send the write request again.
/// </summary>
public interface IActionReconciler
{
    Task<ActionReconciliationEvidence> ReconcileAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct);
}

public interface IAgentTool
{
    ToolDescriptor Descriptor { get; }
    Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct);
}

public interface IToolRegistry
{
    IReadOnlyList<ToolDescriptor> List();
    IAgentTool? Find(string name);
}

// ---------------------------------------------------------------- model

/// <summary>
/// The model boundary for planning. It returns text; the decision parser owns the JSON protocol, so
/// any text-completion provider (OpenCode, a local OpenAI-compatible server) can drive the loop.
/// </summary>
public sealed record AgentModelRequest(string SystemPrompt, string UserPrompt);
public sealed record AgentModelResponse(string Text, string Model);

public interface IAgentModel
{
    Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct);
}

// ---------------------------------------------------------------- decision

/// <summary>
/// The actions a model may request. <see cref="ParallelTools"/> and <see cref="Delegate"/> widen the
/// plan without widening privilege: parallel calls must be read-only, and specialists only ever see
/// read-only tools.
/// </summary>
public enum AgentDecisionKind { Tool, Answer, Invalid, ParallelTools, Delegate }

public sealed record AgentDecision(
    AgentDecisionKind Kind,
    string? Thought = null,
    string? Tool = null,
    IReadOnlyDictionary<string, string>? Arguments = null,
    string? Answer = null,
    string? Error = null,
    string? Agent = null,
    string? Task = null,
    IReadOnlyList<AgentToolCall>? Calls = null);

public sealed record AgentToolCall(string Tool, IReadOnlyDictionary<string, string> Arguments);

// ---------------------------------------------------------------- persistence

/// <summary>
/// Filters for the run list. A null field does not filter; <see cref="CreatedBefore"/> is exclusive
/// so a date range needs no off-by-one adjustment at midnight. <see cref="Skip"/> pages past the
/// newest rows, which is how an administrator reaches older runs.
/// </summary>
public sealed record AgentRunQuery(
    string? CreatedBy = null,
    AgentRunStatus? Status = null,
    DateTimeOffset? CreatedFrom = null,
    DateTimeOffset? CreatedBefore = null,
    int Take = 20,
    int Skip = 0,
    /// <summary>When set, return only runs shared with at least one of these teams.</summary>
    string[]? SharedWithGroups = null);

public interface IAgentRunStore
{
    Task SaveRunAsync(AgentRun run, CancellationToken ct);
    Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct);

    /// <summary>Status only, so an event-stream poll does not load the whole run row.</summary>
    Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct);

    Task AppendStepAsync(AgentStep step, CancellationToken ct);

    /// <summary>The highest sequence written for a run, or 0 when its timeline is empty.</summary>
    Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// Appends a step only if its sequence is still free. The unique (RunId, Sequence) index makes two
    /// writers of the same slot collide; the sweep uses this so a resume racing it backs off instead of
    /// throwing, and returns false when another writer won.
    /// </summary>
    Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct);
    Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// Steps past <paramref name="afterSequence"/>, ordered by sequence. A stream keeps its own
    /// cursor, so each poll reads only the rows it has not sent yet.
    /// </summary>
    Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct);
    /// <summary>
    /// Persists an action intent before dispatch, or returns the existing record for the same
    /// approval and policy fingerprint. It never overwrites a claimed or completed operation.
    /// </summary>
    Task<ActionRecord> EnsureActionAsync(ActionRecord action, CancellationToken ct);

    /// <summary>The newest durable action record for an approval, or null for a legacy approval.</summary>
    Task<ActionRecord?> GetLatestActionAsync(Guid approvalId, string tenantId, CancellationToken ct);

    /// <summary>All durable action records for a run, oldest first.</summary>
    Task<IReadOnlyList<ActionRecord>> ListActionsAsync(Guid runId, CancellationToken ct);

    /// <summary>
    /// Atomically moves one approved action from ApprovedNotStarted to DispatchStarted and consumes
    /// the approval. Only one worker or recovery path can win; a loser must not dispatch.
    /// </summary>
    Task<ActionRecord?> TryClaimActionAsync(
        Guid actionId, string tenantId, string expectedPolicyFingerprint, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Concludes a dispatched action as ConfirmedSuccess, KnownFailure or OutcomeUnknown. Only a
    /// DispatchStarted action can move, so a recovered or duplicate writer cannot overwrite a result.
    /// </summary>
    Task<bool> TryCompleteActionAsync(
        Guid actionId, string tenantId, ActionExecutionState state, string resultSummary,
        ActionReconciliationEvidence? reconciliation, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Closes an action that never dispatched (expired, denied or stale before dispatch) as a known
    /// failure. A DispatchStarted action is never changed by this method.
    /// </summary>
    Task<bool> TryCloseUnstartedActionAsync(
        Guid actionId, string tenantId, string reason, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Dispatched actions whose run is already terminal. Recovery uses this to reconcile safely
    /// without ever touching a live run or dispatching the write again.
    /// </summary>
    Task<IReadOnlyList<ActionRecord>> ListOrphanedDispatchedActionsAsync(int take, CancellationToken ct);

    Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct);
    Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct);
    Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct);
    Task<IReadOnlyList<AgentRun>> ListRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct);

    /// <summary>The size of the filtered history, ignoring <see cref="AgentRunQuery.Skip"/> and
    /// <see cref="AgentRunQuery.Take"/>, so a pager can show how many pages there are.</summary>
    Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct);
    Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct);
    Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct);
    Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct);

    /// <summary>
    /// Records a decision only while the approval is still pending and its run is in the expected
    /// state: WaitingForApproval for a human decision, or any non-terminal state for the system
    /// Expired retirement. Returns false when another administrator decided it first, when the run
    /// has not reached WaitingForApproval yet (the approval-creation window), or when the run was
    /// cancelled, failed or completed, so the caller can answer 409 instead of resuming twice.
    /// A pending approval can never become executable after its run is terminal.
    /// </summary>
    Task<bool> TryDecideApprovalAsync(
        Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
        DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct);

    /// <summary>
    /// Same conditional decision, with an optional display-only label for the decider. The default
    /// keeps wrappers and fakes that only implement the original method working.
    /// </summary>
    Task<bool> TryDecideApprovalAsync(
        Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
        DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct,
        string? decidedByDisplayName) =>
        TryDecideApprovalAsync(approvalId, tenantId, decision, decidedBy, decidedAt, comment,
            policyFingerprint, ct);

    /// <summary>
    /// Voids a pending approval as rejected without checking the run status. Used only by the
    /// runner to clean up an approval it could not attach to a waiting run after a cancel or
    /// recovery race. An already decided approval is never overwritten.
    /// </summary>
    Task<bool> TryRejectPendingApprovalAsync(
        Guid approvalId, string tenantId, DateTimeOffset decidedAt, string comment, CancellationToken ct) =>
        TryDecideApprovalAsync(approvalId, tenantId, ApprovalDecision.Rejected, "system", decidedAt,
            comment, null, ct);

    /// <summary>
    /// Moves a run that is waiting for approval back onto the queue so the worker resumes it off the
    /// approver's request. Returns false when the run is no longer waiting (cancelled, for example).
    /// </summary>
    Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Moves a waiting or queued run to <see cref="AgentRunStatus.Running"/> on resume. Conditional,
    /// so a cancel, recovery or an already-running driver is never overwritten by a second loop.
    /// </summary>
    Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Updates only <c>StepsUsed</c> and <c>UpdatedAt</c> while the persisted status is still
    /// <paramref name="expectedStatus"/>. Returns false when the run was cancelled or recovered
    /// elsewhere; the caller must not write a stale full snapshot over it.
    /// </summary>
    Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct);

    /// <summary>Sets <see cref="AgentRunStatus.WaitingForApproval"/> only while the run is still in
    /// <paramref name="expectedStatus"/>.</summary>
    Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct);

    /// <summary>Completes the run only while it is still in <paramref name="expectedStatus"/>.</summary>
    Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct);

    /// <summary>Fails the run only while it is still in <paramref name="expectedStatus"/>.</summary>
    Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt,
        CancellationToken ct);

    /// <summary>
    /// Fails runs that are still <see cref="AgentRunStatus.Running"/> but have not been saved since
    /// <paramref name="staleBefore"/>. The transition must be conditional so concurrent replicas
    /// cannot recover the same run twice; each transitioned run is returned for audit.
    /// </summary>
    Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(
        DateTimeOffset staleBefore, string failureReason, DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Refreshes <c>UpdatedAt</c> only while the run is still <see cref="AgentRunStatus.Running"/>.
    /// Returns false when the run was cancelled or recovered elsewhere, which stops the loop.
    /// </summary>
    Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct);

    /// <summary>
    /// Replaces the teams a run is shared with. Only the owner may change it, so a caller who does
    /// not own the run gets null, reported the same way as a missing run. An empty array makes the
    /// run private again.
    /// </summary>
    Task<AgentRun?> SetSharedGroupsAsync(
        Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct);

    /// <summary>
    /// Cancels a run that is running or waiting for approval. <paramref name="createdBy"/> restricts
    /// the change to the owner; null lets an administrator cancel any run in the tenant.
    /// </summary>
    Task<AgentRun?> CancelAsync(Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Deletes finished runs older than the cutoff; steps and approvals cascade.</summary>
    Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct);

    /// <summary>
    /// Expires pending approvals requested before <paramref name="issuedBefore"/> and fails the run
    /// that is still waiting on them. The approval transition is conditional, so two replicas cannot
    /// expire the same approval twice. Returns the approvals this call expired, for auditing.
    /// </summary>
    Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(
        DateTimeOffset issuedBefore, DateTimeOffset now, int take, CancellationToken ct);

    /// <summary>Tenant-independent counts for the operational gauges.</summary>
    Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct);

    /// <summary>
    /// Atomically moves the oldest <see cref="AgentRunStatus.Queued"/> run to
    /// <see cref="AgentRunStatus.Running"/> and returns it. Conditional update, so two workers can
    /// poll concurrently without executing the same run twice.
    /// </summary>
    Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct);
}

public sealed record AgentBacklog(
    int PendingApprovals, int RunningRuns, double OldestRunningAgeSeconds,
    double OldestPendingApprovalAgeSeconds = 0);

/// <summary>What a stream poll needs to know about a run without reading its goal, answer or scope.</summary>
public sealed record AgentRunState(AgentRunStatus Status, DateTimeOffset? UpdatedAt);

public interface IServiceHealthStore
{
    Task<IReadOnlyList<ServiceHealth>> ListAsync(string tenantId, CancellationToken ct);
    Task<ServiceHealth?> GetAsync(string tenantId, string name, CancellationToken ct);
    Task UpsertAsync(ServiceHealth health, CancellationToken ct);
    Task RecordRestartAsync(string tenantId, string name, DateTimeOffset at, CancellationToken ct);
}

public interface IIncidentTicketStore
{
    /// <summary>
    /// Newest tickets in the tenant. A null <paramref name="status"/> returns every status; the
    /// open-queue callers pass <c>"open"</c> so a closed ticket is never mistaken for an active one.
    /// </summary>
    Task<IReadOnlyList<IncidentTicket>> ListAsync(
        string tenantId, string? service, string? status, int take, CancellationToken ct);

    Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct);

    /// <summary>Creates a ticket with an optional display-only creator label snapshot.</summary>
    Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct, string? createdByDisplayName) =>
        CreateAsync(tenantId, service, severity, summary, createdBy, now, ct);

    /// <summary>
    /// Moves one open ticket to resolved and records who closed it. Returns null when no open
    /// ticket with that id exists in the tenant, so a replayed resolve reports nothing changed
    /// instead of succeeding twice.
    /// </summary>
    Task<IncidentTicket?> ResolveAsync(
        Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct);

    /// <summary>Resolves a ticket with an optional display-only resolver label snapshot.</summary>
    Task<IncidentTicket?> ResolveAsync(
        Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct,
        string? resolvedByDisplayName) =>
        ResolveAsync(id, tenantId, resolvedBy, now, ct);
}

// ---------------------------------------------------------------- queue

public interface IAgentRunQueue
{
    /// <summary>Creates a <see cref="AgentRunStatus.Queued"/> run and returns before any model call.</summary>
    Task<AgentRun> EnqueueAsync(StartAgentRun command, string userId, AccessScope scope, CancellationToken ct);

    /// <summary>The next claimable run, already moved to running, or null when the queue is empty.</summary>
    Task<AgentRun?> ClaimNextAsync(CancellationToken ct);
}

// ---------------------------------------------------------------- commands

public sealed record StartAgentRun(
    string Goal, PlaybookSnapshot? Playbook = null, string? CreatedByDisplayName = null);
