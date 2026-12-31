using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// In-memory trajectory store for tests and local exploration. It mirrors the PostgreSQL semantics:
/// last write wins per run, steps append in sequence order, one approval per invocation.
/// </summary>
public sealed class InMemoryAgentRunStore : IAgentRunStore
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, AgentRun> _runs = [];
    private readonly List<AgentStep> _steps = [];
    private readonly List<ApprovalRequest> _approvals = [];
    private readonly List<ActionRecord> _actions = [];

    public Task SaveRunAsync(AgentRun run, CancellationToken ct)
    {
        lock (_gate) _runs[run.Id] = run;
        return Task.CompletedTask;
    }

    public Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_runs.TryGetValue(id, out var run) && run.TenantId == tenantId ? run : null);
    }

    public Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_runs.TryGetValue(id, out var run) && run.TenantId == tenantId
                ? new AgentRunState(run.Status, run.UpdatedAt)
                : null);
    }

    public Task AppendStepAsync(AgentStep step, CancellationToken ct)
    {
        lock (_gate) _steps.Add(step);
        return Task.CompletedTask;
    }

    public Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_steps
                .Where(step => step.RunId == runId)
                .Select(step => step.Sequence)
                .DefaultIfEmpty(0)
                .Max());
    }

    public Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_steps.Any(existing => existing.RunId == step.RunId && existing.Sequence == step.Sequence))
                return Task.FromResult(false);
            _steps.Add(step);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<AgentStep>>(
                _steps.Where(step => step.RunId == runId).OrderBy(step => step.Sequence).ToArray());
    }

    public Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<AgentStep>>(_steps
                .Where(step => step.RunId == runId && step.Sequence > afterSequence)
                .OrderBy(step => step.Sequence)
                .ToArray());
    }

    public Task<ActionRecord> EnsureActionAsync(ActionRecord action, CancellationToken ct)
    {
        lock (_gate)
        {
            var existing = _actions.FirstOrDefault(entry =>
                entry.ApprovalId == action.ApprovalId &&
                string.Equals(entry.PolicyFingerprint, action.PolicyFingerprint, StringComparison.Ordinal));
            if (existing is not null) return Task.FromResult(existing);
            _actions.Add(action);
            return Task.FromResult(action);
        }
    }

    public Task<ActionRecord?> GetLatestActionAsync(Guid approvalId, string tenantId, CancellationToken ct)
    {
        lock (_gate)
        {
            var match = _actions
                .Where(action => action.ApprovalId == approvalId && action.TenantId == tenantId)
                .OrderByDescending(action => action.CreatedAt)
                .ThenByDescending(action => action.Id)
                .FirstOrDefault();
            return Task.FromResult(match);
        }
    }

    public Task<IReadOnlyList<ActionRecord>> ListActionsAsync(Guid runId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ActionRecord>>(_actions
                .Where(action => action.RunId == runId)
                .OrderBy(action => action.CreatedAt)
                .ThenBy(action => action.Id)
                .ToArray());
    }

    public Task<ActionRecord?> TryClaimActionAsync(
        Guid actionId, string tenantId, string expectedPolicyFingerprint, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _actions.FindIndex(action => action.Id == actionId && action.TenantId == tenantId);
            if (index < 0) return Task.FromResult<ActionRecord?>(null);
            var action = _actions[index];
            if (action.State != ActionExecutionState.ApprovedNotStarted ||
                !string.Equals(action.PolicyFingerprint, expectedPolicyFingerprint, StringComparison.Ordinal))
                return Task.FromResult<ActionRecord?>(null);

            var approvalIndex = _approvals.FindIndex(approval =>
                approval.Id == action.ApprovalId && approval.TenantId == tenantId &&
                approval.Decision == ApprovalDecision.Approved && approval.ExecutedAt is null &&
                (approval.PolicyFingerprint is null || approval.PolicyFingerprint == expectedPolicyFingerprint));
            if (approvalIndex < 0) return Task.FromResult<ActionRecord?>(null);

            var claimed = action with
            {
                State = ActionExecutionState.DispatchStarted,
                DispatchStartedAt = now,
                UpdatedAt = now
            };
            _actions[index] = claimed;
            _approvals[approvalIndex] = _approvals[approvalIndex] with
            {
                ExecutedAt = now,
                PolicyFingerprint = expectedPolicyFingerprint
            };
            return Task.FromResult<ActionRecord?>(claimed);
        }
    }

    public Task<bool> TryCompleteActionAsync(
        Guid actionId, string tenantId, ActionExecutionState state, string resultSummary,
        ActionReconciliationEvidence? reconciliation, DateTimeOffset now, CancellationToken ct)
    {
        if (state is not (ActionExecutionState.ConfirmedSuccess or ActionExecutionState.KnownFailure or ActionExecutionState.OutcomeUnknown))
            throw new ArgumentOutOfRangeException(nameof(state), "Only a terminal action state can complete a dispatch.");

        lock (_gate)
        {
            var index = _actions.FindIndex(action =>
                action.Id == actionId && action.TenantId == tenantId &&
                action.State == ActionExecutionState.DispatchStarted);
            if (index < 0) return Task.FromResult(false);
            _actions[index] = _actions[index] with
            {
                State = state,
                ResultSummary = resultSummary,
                Reconciliation = reconciliation,
                CompletedAt = now,
                UpdatedAt = now
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryCloseUnstartedActionAsync(
        Guid actionId, string tenantId, string reason, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _actions.FindIndex(action =>
                action.Id == actionId && action.TenantId == tenantId &&
                action.State == ActionExecutionState.ApprovedNotStarted);
            if (index < 0) return Task.FromResult(false);
            _actions[index] = _actions[index] with
            {
                State = ActionExecutionState.KnownFailure,
                ResultSummary = reason,
                CompletedAt = now,
                UpdatedAt = now
            };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<ActionRecord>> ListOrphanedDispatchedActionsAsync(int take, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ActionRecord>>(_actions
                .Where(action => action.State == ActionExecutionState.DispatchStarted &&
                    _runs.TryGetValue(action.RunId, out var run) &&
                    run.Status is AgentRunStatus.Failed or AgentRunStatus.Cancelled or AgentRunStatus.Completed)
                .OrderBy(action => action.DispatchStartedAt)
                .Take(take)
                .ToArray());
    }

    public Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _approvals.FindIndex(entry => entry.Id == request.Id);
            if (index >= 0) _approvals[index] = request;
            else _approvals.Add(request);
        }
        return Task.CompletedTask;
    }

    public Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct)
    {
        lock (_gate)
        {
            var match = _approvals
                .Where(entry => entry.RunId == runId && entry.ToolName == toolName && entry.ArgumentsHash == argumentsHash)
                .OrderByDescending(entry => entry.CreatedAt)
                .FirstOrDefault();
            return Task.FromResult(match);
        }
    }

    public Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct)
    {
        lock (_gate)
        {
            var match = _approvals
                .Where(entry => entry.RunId == runId)
                .OrderByDescending(entry => entry.CreatedAt)
                .FirstOrDefault();
            return Task.FromResult(match);
        }
    }

    public Task<IReadOnlyList<AgentRun>> ListRunsAsync(
        string tenantId, AgentRunQuery query, CancellationToken ct)
    {
        lock (_gate)
        {
            var runs = _runs.Values
                .Where(run => Matches(run, tenantId, query))
                .OrderByDescending(run => run.CreatedAt)
                // Same tie-breaker as the Postgres store, so paging is stable when timestamps repeat.
                .ThenByDescending(run => run.Id)
                .Skip(Math.Max(query.Skip, 0))
                .Take(Math.Clamp(query.Take, 1, 100))
                .ToArray();
            return Task.FromResult<IReadOnlyList<AgentRun>>(runs);
        }
    }

    public Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_runs.Values.Count(run => Matches(run, tenantId, query)));
    }

    /// <summary>The filters the list and its count share, so a page and its total cannot drift apart.</summary>
    private static bool Matches(AgentRun run, string tenantId, AgentRunQuery query) =>
        run.TenantId == tenantId &&
        (string.IsNullOrWhiteSpace(query.CreatedBy) || run.CreatedBy == query.CreatedBy) &&
        (query.Status is null || run.Status == query.Status) &&
        (query.CreatedFrom is null || run.CreatedAt >= query.CreatedFrom) &&
        (query.CreatedBefore is null || run.CreatedAt < query.CreatedBefore) &&
        (query.SharedWithGroups is null ||
         (run.SharedGroups is { Length: > 0 } shared &&
          shared.Any(group => query.SharedWithGroups.Contains(group))));

    public Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ApprovalRequest>>(
                _approvals.Where(entry => entry.RunId == runId).OrderBy(entry => entry.CreatedAt).ToArray());
    }

    public Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<ApprovalRequest>>(_approvals
                .Where(entry => entry.TenantId == tenantId && entry.Decision == ApprovalDecision.Pending)
                .OrderBy(entry => entry.CreatedAt)
                .Take(take)
                .ToArray());
    }

    public Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct)
    {
        lock (_gate)
        {
            var match = _approvals.FirstOrDefault(entry => entry.Id == approvalId && entry.TenantId == tenantId);
            return Task.FromResult(match);
        }
    }

    public Task<bool> TryDecideApprovalAsync(
        Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
        DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct) =>
        TryDecideApprovalAsync(approvalId, tenantId, decision, decidedBy, decidedAt, comment,
            policyFingerprint, ct, null);

    public Task<bool> TryDecideApprovalAsync(
        Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
        DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct,
        string? decidedByDisplayName)
    {
        lock (_gate)
        {
            // A human decision is recorded only once the run is WaitingForApproval; the system
            // Expired retirement can still race the resume path on any non-terminal run.
            var index = _approvals.FindIndex(entry =>
                entry.Id == approvalId && entry.TenantId == tenantId && entry.Decision == ApprovalDecision.Pending &&
                _runs.TryGetValue(entry.RunId, out var run) &&
                (decision == ApprovalDecision.Expired
                    ? run.Status is AgentRunStatus.Running or AgentRunStatus.WaitingForApproval or AgentRunStatus.Queued
                    : run.Status == AgentRunStatus.WaitingForApproval));
            if (index < 0) return Task.FromResult(false);
            _approvals[index] = _approvals[index] with
            {
                Decision = decision,
                DecidedBy = decidedBy,
                DecidedByDisplayName = decidedByDisplayName,
                DecidedAt = decidedAt,
                Comment = comment,
                PolicyFingerprint = policyFingerprint
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryRejectPendingApprovalAsync(
        Guid approvalId, string tenantId, DateTimeOffset decidedAt, string comment, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _approvals.FindIndex(entry =>
                entry.Id == approvalId && entry.TenantId == tenantId && entry.Decision == ApprovalDecision.Pending);
            if (index < 0) return Task.FromResult(false);
            _approvals[index] = _approvals[index] with
            {
                Decision = ApprovalDecision.Rejected,
                DecidedBy = "system",
                DecidedAt = decidedAt,
                Comment = comment
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId ||
                run.Status != AgentRunStatus.WaitingForApproval)
                return Task.FromResult(false);
            _runs[id] = run with { Status = AgentRunStatus.Queued, UpdatedAt = now };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId ||
                run.Status is not (AgentRunStatus.Queued or AgentRunStatus.WaitingForApproval))
                return Task.FromResult(false);
            _runs[id] = run with { Status = AgentRunStatus.Running, UpdatedAt = now };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId || run.Status != expectedStatus)
                return Task.FromResult(false);
            _runs[id] = run with { StepsUsed = stepsUsed, UpdatedAt = updatedAt };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId || run.Status != expectedStatus)
                return Task.FromResult(false);
            _runs[id] = run with { Status = AgentRunStatus.WaitingForApproval, StepsUsed = stepsUsed, UpdatedAt = updatedAt };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId || run.Status != expectedStatus)
                return Task.FromResult(false);
            _runs[id] = run with
            {
                Status = AgentRunStatus.Completed,
                Answer = answer,
                StepsUsed = stepsUsed,
                UpdatedAt = updatedAt,
                CompletedAt = completedAt
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt,
        CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId || run.Status != expectedStatus)
                return Task.FromResult(false);
            _runs[id] = run with
            {
                Status = AgentRunStatus.Failed,
                FailureReason = failureReason,
                StepsUsed = stepsUsed,
                UpdatedAt = updatedAt,
                CompletedAt = completedAt
            };
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(
        DateTimeOffset staleBefore, string failureReason, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var recovered = new List<AgentRun>();
            foreach (var (id, run) in _runs.ToArray())
            {
                if (run.Status != AgentRunStatus.Running || (run.UpdatedAt ?? run.CreatedAt) >= staleBefore)
                    continue;
                var failed = run with
                {
                    Status = AgentRunStatus.Failed,
                    FailureReason = failureReason,
                    UpdatedAt = now,
                    CompletedAt = now
                };
                _runs[id] = failed;
                VoidPendingApprovals(id, now, "Run interrupted.");
                recovered.Add(failed);
            }
            return Task.FromResult<IReadOnlyList<AgentRun>>(recovered);
        }
    }

    public Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId ||
                run.Status != AgentRunStatus.Running)
                return Task.FromResult(false);
            _runs[id] = run with { UpdatedAt = updatedAt };
            return Task.FromResult(true);
        }
    }

    public Task<AgentRun?> CancelAsync(
        Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId ||
                (createdBy is not null && run.CreatedBy != createdBy) ||
                run.Status is not (AgentRunStatus.Running or AgentRunStatus.WaitingForApproval or AgentRunStatus.Queued))
                return Task.FromResult<AgentRun?>(null);

            var cancelled = run with
            {
                Status = AgentRunStatus.Cancelled,
                FailureReason = "cancelled_by_user",
                UpdatedAt = now,
                CompletedAt = now
            };
            _runs[id] = cancelled;
            VoidPendingApprovals(id, now, "Run cancelled.");
            return Task.FromResult<AgentRun?>(cancelled);
        }
    }

    public Task<AgentRun?> SetSharedGroupsAsync(
        Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(id, out var run) || run.TenantId != tenantId || run.CreatedBy != createdBy)
                return Task.FromResult<AgentRun?>(null);
            var shared = run with { SharedGroups = groups.Length == 0 ? null : groups };
            _runs[id] = shared;
            return Task.FromResult<AgentRun?>(shared);
        }
    }

    public Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var next = _runs.Values
                .Where(run => run.Status == AgentRunStatus.Queued)
                .OrderBy(run => run.CreatedAt)
                .FirstOrDefault();
            if (next is null) return Task.FromResult<AgentRun?>(null);

            var claimed = next with { Status = AgentRunStatus.Running, UpdatedAt = now };
            _runs[claimed.Id] = claimed;
            return Task.FromResult<AgentRun?>(claimed);
        }
    }

    public Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        lock (_gate)
        {
            var expired = _runs.Values
                .Where(run => run.CompletedAt is not null && run.CompletedAt < olderThan)
                .Select(run => run.Id)
                .ToHashSet();
            foreach (var id in expired) _runs.Remove(id);
            _steps.RemoveAll(step => expired.Contains(step.RunId));
            _approvals.RemoveAll(approval => expired.Contains(approval.RunId));
            _actions.RemoveAll(action => expired.Contains(action.RunId));
            return Task.FromResult(expired.Count);
        }
    }

    public Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(
        DateTimeOffset issuedBefore, DateTimeOffset now, int take, CancellationToken ct)
    {
        lock (_gate)
        {
            var candidates = _approvals
                .Where(approval => approval.Decision == ApprovalDecision.Pending && approval.CreatedAt < issuedBefore)
                .OrderBy(approval => approval.CreatedAt)
                .Take(take)
                .ToArray();

            var expired = new List<ApprovalRequest>(candidates.Length);
            foreach (var candidate in candidates)
            {
                var index = _approvals.FindIndex(approval =>
                    approval.Id == candidate.Id && approval.Decision == ApprovalDecision.Pending);
                if (index < 0) continue;

                var updated = _approvals[index] with
                {
                    Decision = ApprovalDecision.Expired,
                    DecidedBy = "system",
                    DecidedAt = now,
                    Comment = ApprovalPolicy.ExpiredComment
                };
                _approvals[index] = updated;

                if (_runs.TryGetValue(updated.RunId, out var run) && run.Status == AgentRunStatus.WaitingForApproval)
                {
                    _runs[updated.RunId] = run with
                    {
                        Status = AgentRunStatus.Failed,
                        FailureReason = ApprovalPolicy.ExpiredFailureReason,
                        UpdatedAt = now,
                        CompletedAt = now
                    };
                }

                expired.Add(updated);
            }

            return Task.FromResult<IReadOnlyList<ApprovalRequest>>(expired);
        }
    }

    public Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var pendingApprovals = _approvals
                .Where(approval => approval.Decision == ApprovalDecision.Pending)
                .ToArray();
            var running = _runs.Values.Where(run => run.Status == AgentRunStatus.Running).ToArray();
            var oldestAge = running.Length == 0
                ? 0
                : running.Max(run => Math.Max(0, (now - (run.UpdatedAt ?? run.CreatedAt)).TotalSeconds));
            var oldestPendingAge = pendingApprovals.Length == 0
                ? 0
                : pendingApprovals.Max(approval => Math.Max(0, (now - approval.CreatedAt).TotalSeconds));
            return Task.FromResult(new AgentBacklog(pendingApprovals.Length, running.Length, oldestAge, oldestPendingAge));
        }
    }

    private void VoidPendingApprovals(Guid runId, DateTimeOffset now, string comment)
    {
        for (var index = 0; index < _approvals.Count; index++)
        {
            if (_approvals[index].RunId != runId || _approvals[index].Decision != ApprovalDecision.Pending)
                continue;
            _approvals[index] = _approvals[index] with
            {
                Decision = ApprovalDecision.Rejected,
                DecidedBy = "system",
                DecidedAt = now,
                Comment = comment
            };
        }
    }

    /// <summary>Test hook: decide a pending approval the way the phase-4 endpoint will.</summary>
    public void Decide(ApprovalRequest request, ApprovalDecision decision, string decidedBy, string? comment = null, DateTimeOffset? decidedAt = null)
    {
        lock (_gate)
        {
            var index = _approvals.FindIndex(entry => entry.Id == request.Id);
            if (index < 0) throw new InvalidOperationException("Approval not found.");
            _approvals[index] = _approvals[index] with
            {
                Decision = decision,
                DecidedBy = decidedBy,
                DecidedAt = decidedAt ?? DateTimeOffset.UtcNow,
                Comment = comment
            };
        }
    }

    public IReadOnlyList<ApprovalRequest> Approvals
    {
        get { lock (_gate) return _approvals.ToArray(); }
    }

    public IReadOnlyList<ActionRecord> Actions
    {
        get { lock (_gate) return _actions.ToArray(); }
    }
}
