using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// Durable trajectory store. Each step is written as it happens, so a run that stops for approval or
/// dies with the host can still be inspected and resumed from its recorded position.
/// </summary>
public sealed class PostgresAgentRunStore(KnowledgeDbContext db) : IAgentRunStore
{
    public async Task SaveRunAsync(AgentRun run, CancellationToken ct)
    {
        var row = await db.AgentRuns.SingleOrDefaultAsync(x => x.Id == run.Id, ct);
        if (row is null)
        {
            row = new AgentRunRow { Id = run.Id };
            db.AgentRuns.Add(row);
        }

        row.TenantId = run.TenantId;
        row.CreatedBy = run.CreatedBy;
        row.Goal = run.Goal;
        row.Status = run.Status;
        row.StepsUsed = run.StepsUsed;
        row.MaxSteps = run.MaxSteps;
        row.CreatedAt = run.CreatedAt;
        row.UpdatedAt = run.UpdatedAt;
        row.CompletedAt = run.CompletedAt;
        row.Answer = run.Answer;
        row.FailureReason = run.FailureReason;
        row.ScopeUserIds = run.ScopeUserIds;
        row.ScopeGroups = run.ScopeGroups;
        row.ScopeRoles = run.ScopeRoles;
        row.ScopeIsAdministrator = run.ScopeIsAdministrator;
        row.SharedGroups = run.SharedGroups;
        await db.SaveChangesAsync(ct);
    }

    public async Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var row = await db.AgentRuns.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId, ct);
        return row is null ? null : Map(row);
    }

    public async Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct) =>
        await db.AgentRuns.AsNoTracking()
            .Where(x => x.Id == id && x.TenantId == tenantId)
            .Select(x => new AgentRunState(x.Status, x.UpdatedAt))
            .FirstOrDefaultAsync(ct);

    public async Task AppendStepAsync(AgentStep step, CancellationToken ct)
    {
        db.AgentSteps.Add(new AgentStepRow
        {
            Id = step.Id,
            RunId = step.RunId,
            Sequence = step.Sequence,
            Kind = step.Kind,
            Summary = step.Summary,
            ToolName = step.ToolName,
            ToolArguments = step.ToolArguments,
            ToolResult = step.ToolResult,
            CreatedAt = step.CreatedAt
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct) =>
        await db.AgentSteps.Where(x => x.RunId == runId)
            .Select(x => (int?)x.Sequence)
            .MaxAsync(ct) ?? 0;

    public async Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct)
    {
        var row = new AgentStepRow
        {
            Id = step.Id,
            RunId = step.RunId,
            Sequence = step.Sequence,
            Kind = step.Kind,
            Summary = step.Summary,
            ToolName = step.ToolName,
            ToolArguments = step.ToolArguments,
            ToolResult = step.ToolResult,
            CreatedAt = step.CreatedAt
        };
        db.AgentSteps.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            // Another writer took this (RunId, Sequence). The timeline already explains the run, so the
            // loser gives up its duplicate rather than failing the caller.
            db.Entry(row).State = EntityState.Detached;
            return false;
        }
    }

    public async Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct) =>
        await db.AgentSteps.AsNoTracking()
            .Where(x => x.RunId == runId)
            .OrderBy(x => x.Sequence)
            .Select(x => new AgentStep(x.Id, x.RunId, x.Sequence, x.Kind, x.Summary,
                x.ToolName, x.ToolArguments, x.ToolResult, x.CreatedAt))
            .ToListAsync(ct);

    public async Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct) =>
        await db.AgentSteps.AsNoTracking()
            .Where(x => x.RunId == runId && x.Sequence > afterSequence)
            .OrderBy(x => x.Sequence)
            .Select(x => new AgentStep(x.Id, x.RunId, x.Sequence, x.Kind, x.Summary,
                x.ToolName, x.ToolArguments, x.ToolResult, x.CreatedAt))
            .ToListAsync(ct);

    public async Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct)
    {
        var row = await db.AgentApprovals.SingleOrDefaultAsync(x => x.Id == request.Id, ct);
        if (row is null)
        {
            row = new ApprovalRow { Id = request.Id };
            db.AgentApprovals.Add(row);
        }

        row.RunId = request.RunId;
        row.TenantId = request.TenantId;
        row.ToolName = request.ToolName;
        row.ArgumentsHash = request.ArgumentsHash;
        row.Arguments = request.Arguments;
        row.RequestedBy = request.RequestedBy;
        row.Decision = request.Decision;
        row.CreatedAt = request.CreatedAt;
        row.DecidedBy = request.DecidedBy;
        row.DecidedAt = request.DecidedAt;
        row.Comment = request.Comment;
        row.ExecutedAt = request.ExecutedAt;
        row.PolicyFingerprint = request.PolicyFingerprint;
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> TryDecideApprovalAsync(
        Guid approvalId, string tenantId, ApprovalDecision decision, string decidedBy,
        DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct)
    {
        // Conditional update: the pending check in the endpoint happens before this write, so two
        // administrators can both pass it, and a cancel/recovery can terminate the run meanwhile.
        // A human decision is accepted only once the run has reached WaitingForApproval, so a click
        // during the brief approval-creation window (run still Running) is refused instead of
        // leaving a decided approval on a run that has not parked. The system Expired retirement is
        // still allowed on a non-terminal run because it can race the resume path.
        var candidates = db.AgentApprovals
            .Where(x => x.Id == approvalId && x.TenantId == tenantId && x.Decision == ApprovalDecision.Pending);
        if (decision == ApprovalDecision.Expired)
        {
            candidates = candidates.Where(x => db.AgentRuns.Any(r => r.Id == x.RunId &&
                (r.Status == AgentRunStatus.Running ||
                 r.Status == AgentRunStatus.WaitingForApproval ||
                 r.Status == AgentRunStatus.Queued)));
        }
        else
        {
            candidates = candidates.Where(x => db.AgentRuns.Any(r => r.Id == x.RunId &&
                r.Status == AgentRunStatus.WaitingForApproval));
        }
        var affected = await candidates
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Decision, decision)
                .SetProperty(x => x.DecidedBy, decidedBy)
                .SetProperty(x => x.DecidedAt, (DateTimeOffset?)decidedAt)
                .SetProperty(x => x.Comment, comment)
                .SetProperty(x => x.PolicyFingerprint, policyFingerprint), ct);
        return affected > 0;
    }

    public async Task<bool> TryRejectPendingApprovalAsync(
        Guid approvalId, string tenantId, DateTimeOffset decidedAt, string comment, CancellationToken ct)
    {
        var affected = await db.AgentApprovals
            .Where(x => x.Id == approvalId && x.TenantId == tenantId && x.Decision == ApprovalDecision.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Decision, ApprovalDecision.Rejected)
                .SetProperty(x => x.DecidedBy, "system")
                .SetProperty(x => x.DecidedAt, (DateTimeOffset?)decidedAt)
                .SetProperty(x => x.Comment, comment), ct);
        return affected > 0;
    }

    public async Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == AgentRunStatus.WaitingForApproval)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, AgentRunStatus.Queued)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)now), ct);
        return affected > 0;
    }

    public async Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct)
    {
        // Only WaitingForApproval or Queued transitions to Running. A Running row belongs to an
        // active driver (the original runner or the worker after an atomic queue claim), so a
        // second resume must never start another driver for it.
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId &&
                        (x.Status == AgentRunStatus.Queued ||
                         x.Status == AgentRunStatus.WaitingForApproval))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, AgentRunStatus.Running)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)now), ct);
        return affected > 0;
    }

    public async Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct)
    {
        // Only the progress columns: a full-row save could overwrite a terminal status, answer or
        // sharing change written by another request while the tool was running.
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.StepsUsed, stepsUsed)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)updatedAt), ct);
        return affected > 0;
    }

    public async Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct)
    {
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, AgentRunStatus.WaitingForApproval)
                .SetProperty(x => x.StepsUsed, stepsUsed)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)updatedAt), ct);
        return affected > 0;
    }

    public async Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct)
    {
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, AgentRunStatus.Completed)
                .SetProperty(x => x.Answer, answer)
                .SetProperty(x => x.StepsUsed, stepsUsed)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)updatedAt)
                .SetProperty(x => x.CompletedAt, (DateTimeOffset?)completedAt), ct);
        return affected > 0;
    }

    public async Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
        int stepsUsed, string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt,
        CancellationToken ct)
    {
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, AgentRunStatus.Failed)
                .SetProperty(x => x.FailureReason, failureReason)
                .SetProperty(x => x.StepsUsed, stepsUsed)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)updatedAt)
                .SetProperty(x => x.CompletedAt, (DateTimeOffset?)completedAt), ct);
        return affected > 0;
    }

    public async Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct)
    {
        var row = await db.AgentApprovals.AsNoTracking()
            .Where(x => x.RunId == runId && x.ToolName == toolName && x.ArgumentsHash == argumentsHash)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : Map(row);
    }

    public async Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct)
    {
        var row = await db.AgentApprovals.AsNoTracking()
            .Where(x => x.RunId == runId)
            .OrderByDescending(x => x.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<AgentRun>> ListRunsAsync(
        string tenantId, AgentRunQuery query, CancellationToken ct)
    {
        var rows = await Filtered(tenantId, query)
            .OrderByDescending(x => x.CreatedAt)
            // Postgres leaves equal timestamps unordered, so Id breaks the tie and a page boundary
            // cannot repeat or skip a run created in the same instant.
            .ThenByDescending(x => x.Id)
            .Skip(Math.Max(query.Skip, 0))
            .Take(Math.Clamp(query.Take, 1, 100))
            .ToListAsync(ct);
        return rows.Select(Map).ToArray();
    }

    public Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
        Filtered(tenantId, query).CountAsync(ct);

    /// <summary>
    /// The filters the list and its count share. They are written once so a page and the total it is
    /// compared against cannot drift apart.
    /// </summary>
    private IQueryable<AgentRunRow> Filtered(string tenantId, AgentRunQuery query)
    {
        var runs = db.AgentRuns.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(query.CreatedBy))
            runs = runs.Where(x => x.CreatedBy == query.CreatedBy);
        if (query.Status is { } status)
            runs = runs.Where(x => x.Status == status);
        if (query.CreatedFrom is { } from)
            runs = runs.Where(x => x.CreatedAt >= from);
        if (query.CreatedBefore is { } before)
            runs = runs.Where(x => x.CreatedAt < before);
        if (query.SharedWithGroups is { } groups)
            runs = runs.Where(x => x.SharedGroups != null && x.SharedGroups.Any(group => groups.Contains(group)));
        return runs;
    }

    public async Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct)
    {
        var rows = await db.AgentApprovals.AsNoTracking()
            .Where(x => x.RunId == runId)
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(Map).ToArray();
    }

    public async Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct)
    {
        var rows = await db.AgentApprovals.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Decision == ApprovalDecision.Pending)
            .OrderBy(x => x.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
        return rows.Select(Map).ToArray();
    }

    public async Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct)
    {
        var row = await db.AgentApprovals.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == approvalId && x.TenantId == tenantId, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(
        DateTimeOffset staleBefore, string failureReason, DateTimeOffset now, CancellationToken ct)
    {
        var candidates = await db.AgentRuns.AsNoTracking()
            .Where(x => x.Status == AgentRunStatus.Running && (x.UpdatedAt ?? x.CreatedAt) < staleBefore)
            .OrderBy(x => x.CreatedAt)
            .Take(MaxRecoveryBatch)
            .Select(x => x.Id)
            .ToListAsync(ct);
        if (candidates.Count == 0) return [];

        var recoveredIds = new List<Guid>(candidates.Count);
        foreach (var id in candidates)
        {
            // Conditional update: a replica that already recovered the run, or a run that just made
            // progress, loses the race and is left alone.
            var affected = await db.AgentRuns
                .Where(x => x.Id == id && x.Status == AgentRunStatus.Running &&
                            (x.UpdatedAt ?? x.CreatedAt) < staleBefore)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, AgentRunStatus.Failed)
                    .SetProperty(x => x.FailureReason, failureReason)
                    .SetProperty(x => x.CompletedAt, (DateTimeOffset?)now)
                    .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)now), ct);
            if (affected == 0) continue;
            recoveredIds.Add(id);
            // The run is over; an approval for it must not stay actionable in the inbox.
            await db.AgentApprovals.Where(a => a.RunId == id && a.Decision == ApprovalDecision.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(a => a.Decision, ApprovalDecision.Rejected)
                    .SetProperty(a => a.DecidedBy, "system")
                    .SetProperty(a => a.DecidedAt, (DateTimeOffset?)now)
                    .SetProperty(a => a.Comment, "Run interrupted."), ct);
        }

        if (recoveredIds.Count == 0) return [];
        var rows = await db.AgentRuns.AsNoTracking()
            .Where(x => recoveredIds.Contains(x.Id))
            .OrderBy(x => x.CreatedAt)
            .ToListAsync(ct);
        return rows.Select(Map).ToArray();
    }

    public async Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct)
    {
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == AgentRunStatus.Running)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.UpdatedAt, (DateTimeOffset?)updatedAt), ct);
        return affected > 0;
    }

    public async Task<AgentRun?> CancelAsync(
        Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct)
    {
        var query = db.AgentRuns.Where(x => x.Id == id && x.TenantId == tenantId &&
            (x.Status == AgentRunStatus.Running || x.Status == AgentRunStatus.WaitingForApproval ||
             x.Status == AgentRunStatus.Queued));
        if (createdBy is not null) query = query.Where(x => x.CreatedBy == createdBy);

        var affected = await query.ExecuteUpdateAsync(setters => setters
            .SetProperty(x => x.Status, AgentRunStatus.Cancelled)
            .SetProperty(x => x.FailureReason, "cancelled_by_user")
            .SetProperty(x => x.CompletedAt, (DateTimeOffset?)now)
            .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)now), ct);
        if (affected == 0) return null;
        await db.AgentApprovals.Where(a => a.RunId == id && a.Decision == ApprovalDecision.Pending)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(a => a.Decision, ApprovalDecision.Rejected)
                .SetProperty(a => a.DecidedBy, "system")
                .SetProperty(a => a.DecidedAt, (DateTimeOffset?)now)
                .SetProperty(a => a.Comment, "Run cancelled."), ct);
        return await GetRunAsync(id, tenantId, ct);
    }

    public async Task<AgentRun?> SetSharedGroupsAsync(
        Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct)
    {
        var shared = groups.Length == 0 ? null : groups;
        var affected = await db.AgentRuns
            .Where(x => x.Id == id && x.TenantId == tenantId && x.CreatedBy == createdBy)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.SharedGroups, shared), ct);
        return affected == 0 ? null : await GetRunAsync(id, tenantId, ct);
    }

    public async Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Claim with a conditional update: a second worker that selected the same row loses the
        // race and simply polls again, so a run is never executed twice.
        var candidate = await db.AgentRuns.AsNoTracking()
            .Where(x => x.Status == AgentRunStatus.Queued)
            .OrderBy(x => x.CreatedAt)
            .Select(x => (Guid?)x.Id)
            .FirstOrDefaultAsync(ct);
        if (candidate is null) return null;

        var affected = await db.AgentRuns
            .Where(x => x.Id == candidate.Value && x.Status == AgentRunStatus.Queued)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, AgentRunStatus.Running)
                .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)now), ct);
        if (affected == 0) return null;

        var row = await db.AgentRuns.AsNoTracking().SingleOrDefaultAsync(x => x.Id == candidate.Value, ct);
        return row is null ? null : Map(row);
    }

    public async Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        await db.AgentRuns.Where(x => x.CompletedAt != null && x.CompletedAt < olderThan)
            .ExecuteDeleteAsync(ct);

    public async Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(
        DateTimeOffset issuedBefore, DateTimeOffset now, int take, CancellationToken ct)
    {
        var candidates = await db.AgentApprovals.AsNoTracking()
            .Where(x => x.Decision == ApprovalDecision.Pending && x.CreatedAt < issuedBefore)
            .OrderBy(x => x.CreatedAt)
            .Take(take)
            .ToListAsync(ct);
        if (candidates.Count == 0) return [];

        var expired = new List<ApprovalRequest>(candidates.Count);
        foreach (var row in candidates)
        {
            // Conditional: a decision or a concurrent sweep between the read and this write wins.
            var affected = await db.AgentApprovals
                .Where(x => x.Id == row.Id && x.Decision == ApprovalDecision.Pending)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Decision, ApprovalDecision.Expired)
                    .SetProperty(x => x.DecidedBy, "system")
                    .SetProperty(x => x.DecidedAt, (DateTimeOffset?)now)
                    .SetProperty(x => x.Comment, ApprovalPolicy.ExpiredComment), ct);
            if (affected == 0) continue;

            // The approval is no longer actionable, so the run cannot stay waiting on it.
            await db.AgentRuns
                .Where(x => x.Id == row.RunId && x.Status == AgentRunStatus.WaitingForApproval)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(x => x.Status, AgentRunStatus.Failed)
                    .SetProperty(x => x.FailureReason, ApprovalPolicy.ExpiredFailureReason)
                    .SetProperty(x => x.CompletedAt, (DateTimeOffset?)now)
                    .SetProperty(x => x.UpdatedAt, (DateTimeOffset?)now), ct);

            expired.Add(Map(row) with
            {
                Decision = ApprovalDecision.Expired,
                DecidedBy = "system",
                DecidedAt = now,
                Comment = ApprovalPolicy.ExpiredComment
            });
        }

        return expired;
    }

    public async Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct)
    {
        var pending = await db.AgentApprovals.CountAsync(x => x.Decision == ApprovalDecision.Pending, ct);
        var running = await db.AgentRuns.CountAsync(x => x.Status == AgentRunStatus.Running, ct);

        var oldestPending = await db.AgentApprovals
            .Where(x => x.Decision == ApprovalDecision.Pending)
            .Select(x => (DateTimeOffset?)x.CreatedAt)
            .OrderBy(x => x)
            .FirstOrDefaultAsync(ct);
        var oldestPendingAge = oldestPending is null
            ? 0
            : Math.Max(0, (now - oldestPending.Value).TotalSeconds);

        if (running == 0) return new AgentBacklog(pending, 0, 0, oldestPendingAge);

        var oldest = await db.AgentRuns.Where(x => x.Status == AgentRunStatus.Running)
            .Select(x => x.UpdatedAt ?? x.CreatedAt)
            .OrderBy(x => x)
            .FirstAsync(ct);
        return new AgentBacklog(pending, running, Math.Max(0, (now - oldest).TotalSeconds), oldestPendingAge);
    }

    private const int MaxRecoveryBatch = 500;

    private static ApprovalRequest Map(ApprovalRow row) => new(
        row.Id, row.RunId, row.TenantId, row.ToolName, row.ArgumentsHash, row.Arguments, row.RequestedBy,
        row.Decision, row.CreatedAt, row.DecidedBy, row.DecidedAt, row.Comment, row.ExecutedAt,
        row.PolicyFingerprint);

    private static AgentRun Map(AgentRunRow row) => new(
        row.Id, row.TenantId, row.CreatedBy, row.Goal, row.Status, row.StepsUsed, row.MaxSteps,
        row.CreatedAt, row.UpdatedAt, row.CompletedAt, row.Answer, row.FailureReason,
        row.ScopeUserIds, row.ScopeGroups, row.ScopeRoles, row.ScopeIsAdministrator, row.SharedGroups);
}
