using System.Security.Claims;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Api;

public sealed record StartRunRequest(string Goal, Guid? PlaybookId = null);
public sealed record DecideApprovalRequest(string Decision, string? Comment);
public sealed record ShareRunRequest(string[]? Groups);

public sealed record AgentRunResponse(
    Guid Id,
    string Status,
    string Goal,
    string? Answer,
    string? FailureReason,
    int StepsUsed,
    int MaxSteps,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    string[] SharedGroups,
    string? Model = null,
    Guid? PlaybookId = null,
    string? PlaybookName = null,
    int? PlaybookVersion = null,
    string? PlaybookSnapshot = null,
    string? CreatedByDisplayName = null);

public sealed record AgentStepResponse(
    Guid Id,
    int Sequence,
    string Kind,
    string Summary,
    string? ToolName,
    string? ToolArguments,
    string? ToolResult,
    DateTimeOffset CreatedAt);

public sealed record ApprovalResponse(
    Guid Id,
    Guid RunId,
    string ToolName,
    string Arguments,
    string RequestedBy,
    string Decision,
    DateTimeOffset CreatedAt,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Comment,
    DateTimeOffset? ExecutedAt,
    string? RequestedByDisplayName = null,
    string? DecidedByDisplayName = null);

public sealed record ActionReconciliationResponse(
    bool StateObserved,
    bool? RequestedStateObserved,
    string Summary,
    string Source,
    DateTimeOffset ObservedAt,
    int? DesiredReplicas,
    int? ReadyReplicas);

public sealed record ActionResponse(
    Guid Id,
    string OperationId,
    Guid ApprovalId,
    string ToolName,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DispatchStartedAt,
    DateTimeOffset? CompletedAt,
    string? ResultSummary,
    ActionReconciliationResponse? Reconciliation);

public sealed record AgentRunDetailResponse(
    AgentRunResponse Run,
    IReadOnlyList<AgentStepResponse> Steps,
    IReadOnlyList<ApprovalResponse> Approvals,
    IReadOnlyList<ActionResponse> Actions);

public sealed record ApprovalEvidenceResponse(string Kind, string Title, string Detail);

/// <summary>
/// The approval inbox is a decision surface, so it carries the payload a person needs to decide:
/// the goal, the exact call, what it does, whether it can be undone, and the evidence the agent
/// relied on. The trajectory remains the source of truth; this is a projection of it.
/// </summary>
public sealed record ApprovalContextResponse(
    Guid Id,
    Guid RunId,
    string Goal,
    string ToolName,
    string Arguments,
    string RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? ExpiresAt,
    long? SecondsUntilExpiry,
    string Impact,
    bool Reversible,
    IReadOnlyList<string> PriorTools,
    IReadOnlyList<ApprovalEvidenceResponse> Evidence,
    string Decision,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Comment,
    DateTimeOffset? ExecutedAt,
    string PolicyEnvironment,
    string PolicyRule,
    string PolicySummary,
    bool PolicyAllowed,
    string? PolicyReason,
    string? RequestedByDisplayName = null,
    string? DecidedByDisplayName = null);

public static class AgentEndpoints
{
    public static IEndpointRouteBuilder MapAgentApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api/agent").RequireAuthorization("Employee");

        // Runs execute synchronously so the response carries the first outcome. A model call can take
        // a minute, which is why the UI client timeout is three minutes rather than the default.
        api.MapPost("/runs", async (StartRunRequest body, ClaimsPrincipal user, IAgentRunner runner,
            IAgentRunQueue queue, IOptions<AgentOptions> agentOptions, PlaybookService playbooks,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            if (body.PlaybookId is null && string.IsNullOrWhiteSpace(body.Goal))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["goal"] = ["A goal is required."]
                });

            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var displayName = RequestScope.DisplayName(user);
            var goal = (body.Goal ?? string.Empty).Trim();
            PlaybookSnapshot? snapshot = null;
            if (body.PlaybookId is { } playbookId)
            {
                snapshot = await playbooks.ResolvePublishedAsync(playbookId, scope.TenantId, ct);
                if (snapshot is null)
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["playbookId"] = ["No published playbook with that id exists in this tenant."]
                    });
                goal = snapshot.ResolveGoal();
            }
            try
            {
                var command = new StartAgentRun(goal, snapshot, displayName);
                var queued = agentOptions.Value.QueueRuns;
                var run = queued
                    ? await queue.EnqueueAsync(command, subject, scope, ct)
                    : await runner.StartAsync(command, subject, scope, ct);
                await audit.RecordAsync(scope.TenantId, subject, displayName, "agent.run.start", "agent-run", run.Id.ToString(),
                    $"status={run.Status};steps={run.StepsUsed}" +
                    (snapshot is null ? string.Empty : $";playbook={snapshot.Name};version={snapshot.Version}"),
                    http.TraceIdentifier, ct);
                return queued
                    ? Results.Accepted($"/api/agent/runs/{run.Id}", ToResponse(run))
                    : Results.Created($"/api/agent/runs/{run.Id}", ToResponse(run));
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["goal"] = [ex.Message]
                });
            }
        }).RequireRateLimiting("agent");

        // shared=true switches the list to the team workspace: runs shared with any of the caller's
        // teams instead of runs the caller started. Access still comes from the token's groups.
        api.MapGet("/runs", async (int? take, int? skip, string? status, DateOnly? from, DateOnly? to,
            bool? shared, ClaimsPrincipal user, IAgentRunStore runs, CancellationToken ct) =>
        {
            var filter = RunFilter.Parse(status, from, to);
            if (filter.Error is not null) return filter.Error;

            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var recent = await runs.ListRunsAsync(scope.TenantId, filter.Query(scope, subject,
                Shared: shared == true,
                Take: Math.Clamp(take ?? 20, 1, 100),
                Skip: Math.Clamp(skip ?? 0, 0, 100_000)), ct);
            return Results.Ok(recent.Select(ToResponse));
        });

        // The pager needs the size of the filtered history, not only the page it is showing, so the
        // count is its own read with the same filters rather than a wider query on every page.
        api.MapGet("/runs/count", async (string? status, DateOnly? from, DateOnly? to, bool? shared,
            ClaimsPrincipal user, IAgentRunStore runs, CancellationToken ct) =>
        {
            var filter = RunFilter.Parse(status, from, to);
            if (filter.Error is not null) return filter.Error;

            var scope = RequestScope.From(user);
            var total = await runs.CountRunsAsync(
                scope.TenantId, filter.Query(scope, RequestScope.Subject(user), Shared: shared == true), ct);
            return Results.Ok(new RunCountResponse(total));
        });

        api.MapGet("/runs/{id:guid}", async (Guid id, ClaimsPrincipal user, IAgentRunStore runs, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var run = await runs.GetRunAsync(id, scope.TenantId, ct);
            // A run that belongs to another user and is not shared with one of the caller's teams is
            // reported as missing rather than forbidden, so the response does not confirm that the id
            // exists.
            if (run is null || !CanView(run, scope, subject)) return Results.NotFound();

            var steps = await runs.ListStepsAsync(run.Id, ct);
            var approvals = await runs.ListApprovalsAsync(run.Id, ct);
            var actions = await runs.ListActionsAsync(run.Id, ct);
            return Results.Ok(new AgentRunDetailResponse(
                ToResponse(run), steps.Select(ToResponse).ToArray(), approvals.Select(ToResponse).ToArray(),
                actions.Select(ToResponse).ToArray()));
        });

        api.MapPost("/runs/{id:guid}/cancel",
            async (Guid id, ClaimsPrincipal user, IAgentRunStore runs, IAuditLog audit,
                TimeProvider clock, HttpContext http, CancellationToken ct) =>
            {
                var scope = RequestScope.From(user);
                var subject = RequestScope.Subject(user);
                var run = await runs.GetRunAsync(id, scope.TenantId, ct);
                if (run is null || (!scope.IsAdministrator && run.CreatedBy != subject)) return Results.NotFound();
                if (run.Status is not (AgentRunStatus.Running or AgentRunStatus.WaitingForApproval or AgentRunStatus.Queued))
                    return Conflict("Only a queued, running or waiting run can be cancelled.", http);

                // The store transition is conditional, so a run that finished meanwhile is left alone.
                var cancelled = await runs.CancelAsync(id, scope.TenantId,
                    scope.IsAdministrator ? null : subject, clock.GetUtcNow(), ct);
                if (cancelled is null)
                    return Conflict("The run changed state before it could be cancelled.", http);

                await audit.RecordAsync(scope.TenantId, subject, RequestScope.DisplayName(user),
                    "agent.run.cancel", "agent-run", id.ToString(), "status=cancelled", http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(cancelled));
            });

        // Team workspace: the owner shares a run read-only with teams they belong to. A shared
        // viewer can read the trajectory and follow the stream, but cancel and approval decisions
        // stay with the owner (and administrators for cancel/approvals as before).
        api.MapPut("/runs/{id:guid}/share", async (Guid id, ShareRunRequest body, ClaimsPrincipal user,
            IAgentRunStore runs, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var run = await runs.GetRunAsync(id, scope.TenantId, ct);
            // Only the owner changes sharing; another user's run is reported as missing.
            if (run is null || run.CreatedBy != subject) return Results.NotFound();

            var groups = (body.Groups ?? [])
                .Where(group => !string.IsNullOrWhiteSpace(group))
                .Select(group => group.Trim())
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            if (groups.Length > 20)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["groups"] = ["A run can be shared with at most 20 teams."]
                });
            if (groups.Any(group => group.Length > 128 || !scope.Groups.Contains(group)))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["groups"] = ["Share a run only with a team you belong to."]
                });

            var updated = await runs.SetSharedGroupsAsync(id, scope.TenantId, subject, groups, ct);
            if (updated is null) return Results.NotFound();

            var detail = groups.Length == 0
                ? "status=private"
                : $"groups={string.Join(',', groups)};status=shared";
            await audit.RecordAsync(scope.TenantId, subject, RequestScope.DisplayName(user),
                "agent.run.share", "agent-run", id.ToString(),
                detail.Length > 1024 ? detail[..1024] : detail, http.TraceIdentifier, ct);
            return Results.Ok(ToResponse(updated));
        });

        // Server-sent events over the durable trajectory. Polling the store keeps the stream correct
        // across replicas. Reconnects resume from the browser's Last-Event-ID header, with ?after as
        // the fallback for clients that cannot replay it.
        api.MapGet("/runs/{id:guid}/events", async (Guid id, int? after, ClaimsPrincipal user,
            IAgentRunStore runs, HttpContext http, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var run = await runs.GetRunAsync(id, scope.TenantId, ct);
            if (run is null || !CanView(run, scope, subject)) return Results.NotFound();

            http.Response.ContentType = "text/event-stream";
            http.Response.Headers.CacheControl = "no-cache";
            http.Response.Headers["X-Accel-Buffering"] = "no";
            var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            var lastEventId = int.TryParse(http.Request.Headers["Last-Event-ID"], out var headerAfter)
                ? headerAfter
                : 0;
            var sequence = Math.Max(0, Math.Max(after ?? 0, lastEventId));
            var lastStatus = run.Status;

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    // Cursor query on the (run, sequence) index: each poll reads only unseen steps.
                    var steps = await runs.ListStepsAfterAsync(id, sequence, ct);
                    foreach (var step in steps.OrderBy(step => step.Sequence))
                    {
                        sequence = step.Sequence;
                        await http.Response.WriteAsync(
                            $"id: {step.Sequence}\nevent: step\ndata: {JsonSerializer.Serialize(ToResponse(step), json)}\n\n", ct);
                    }

                    // A poll reads the status only; the full run is loaded once, when the stream ends.
                    var state = await runs.GetRunStateAsync(id, scope.TenantId, ct);
                    if (state is null) break;

                    // A status change is rendered server-side (answer box, approval form), so tell the
                    // page to reload rather than making it poll on its own.
                    if (state.Status != lastStatus)
                    {
                        lastStatus = state.Status;
                        await http.Response.WriteAsync(
                            $"event: status\ndata: {JsonSerializer.Serialize(new { status = state.Status.ToString() }, json)}\n\n", ct);
                    }
                    await http.Response.Body.FlushAsync(ct);

                    if (state.Status is AgentRunStatus.Completed or AgentRunStatus.Failed or AgentRunStatus.Cancelled)
                    {
                        var finished = await runs.GetRunAsync(id, scope.TenantId, ct);
                        if (finished is not null)
                        {
                            await http.Response.WriteAsync(
                                $"event: end\ndata: {JsonSerializer.Serialize(ToResponse(finished), json)}\n\n", ct);
                            await http.Response.Body.FlushAsync(ct);
                        }
                        break;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1), ct);
                }
            }
            catch (OperationCanceledException)
            {
                // The client navigated away; the trajectory is durable, so nothing is lost.
            }

            return Results.Empty;
        });

        var admin = app.MapGroup("/api/agent").RequireAuthorization("Administrator");

        admin.MapGet("/approvals", async (int? take, ClaimsPrincipal user, IAgentRunStore runs,
            IToolRegistry tools, IApprovalPolicyEvaluator policies, IOptions<AgentOptions> agentOptions,
            TimeProvider clock, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            var pending = await runs.ListPendingApprovalsAsync(tenant, Math.Clamp(take ?? 50, 1, 200), ct);
            var now = clock.GetUtcNow();
            var expiryHours = agentOptions.Value.ApprovalExpiryHours;

            // Load each run and its trajectory once, then project every approval on it. The inbox
            // holds a handful of approvals, so this stays a small number of narrow queries.
            var contexts = new List<ApprovalContextResponse>(pending.Count);
            foreach (var group in pending.GroupBy(approval => approval.RunId))
            {
                var run = await runs.GetRunAsync(group.Key, tenant, ct);
                if (run is null) continue;

                var steps = await runs.ListStepsAsync(group.Key, ct);
                foreach (var approval in group)
                {
                    var descriptor = tools.Find(approval.ToolName)?.Descriptor;
                    ApprovalPolicyCheck? policy = descriptor is null
                        ? null
                        : await policies.EvaluateAsync(tenant, descriptor,
                            ApprovalRules.ParseArguments(approval.Arguments), ct);
                    contexts.Add(ToContext(ApprovalContextBuilder.Build(
                        run, approval, steps, descriptor, now, expiryHours, policy)));
                }
            }

            contexts.Sort((left, right) => left.RequestedAt.CompareTo(right.RequestedAt));
            return Results.Ok(contexts);
        });

        admin.MapPost("/runs/{runId:guid}/approvals/{approvalId:guid}",
            async (Guid runId, Guid approvalId, DecideApprovalRequest body, ClaimsPrincipal user,
                IAgentRunStore runs, IAgentRunner runner, IToolRegistry tools,
                IApprovalPolicyEvaluator policies, IOptions<AgentOptions> agentOptions,
                IOptions<IntegrationOptions> integrationOptions, IAuditLog audit, TimeProvider clock,
                HttpContext http, CancellationToken ct) =>
            {
                var decision = (body.Decision ?? string.Empty).Trim().ToLowerInvariant();
                if (decision is not ("approve" or "reject"))
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["decision"] = ["Decision must be 'approve' or 'reject'."]
                    });

                var tenant = RequestScope.Tenant(user);
                var subject = RequestScope.Subject(user);
                var displayName = RequestScope.DisplayName(user);
                var approval = await runs.GetApprovalAsync(approvalId, tenant, ct);
                if (approval is null || approval.RunId != runId) return Results.NotFound();
                if (approval.Decision != ApprovalDecision.Pending)
                    return Conflict("This approval has already been decided.", http);

                var settings = agentOptions.Value;
                if (ApprovalPolicy.IsExpired(approval, settings, clock.GetUtcNow()))
                    return Conflict("This approval has expired; the run must be started again.", http);

                // Four eyes: the person who asked for the action cannot be the person who allows it.
                if (approval.RequestedBy == subject)
                    return Conflict("The requester cannot approve their own tool call.", http);

                // Re-authorize against the policy in force now, not when the request was recorded.
                var tool = tools.Find(approval.ToolName);
                if (tool is null)
                    return Conflict("This tool is no longer registered.", http);
                if (!ToolPolicy.IsAllowed(settings, tool.Descriptor.Name))
                    return Conflict("This tool is disabled for this environment.", http);

                var arguments = ApprovalRules.ParseArguments(approval.Arguments);
                var policy = await policies.EvaluateAsync(tenant, tool.Descriptor, arguments, ct);
                var policyLabel = policy.Allowed ? "allowed" : "denied";
                if (!policy.Allowed && decision == "approve")
                {
                    await audit.RecordAsync(tenant, subject, displayName, "agent.approval.policy", "agent_run",
                        runId.ToString(),
                        $"tool={policy.Tool};environment={policy.Environment};rule={policy.Rule};decision=denied;phase=decision",
                        http.TraceIdentifier, ct);
                    return Conflict(
                        $"The current approval policy does not allow this call: {policy.Reason ?? policy.Summary}", http);
                }

                var fingerprint = ToolPolicy.Fingerprint(tool.Descriptor, settings, integrationOptions.Value);
                if (decision == "approve" && approval.PolicyFingerprint is not null &&
                    approval.PolicyFingerprint != fingerprint)
                {
                    await audit.RecordAsync(tenant, subject, displayName, "agent.approval.policy", "agent_run",
                        runId.ToString(),
                        $"tool={policy.Tool};environment={policy.Environment};rule={policy.Rule};decision=denied;phase=decision;reason=policy_changed",
                        http.TraceIdentifier, ct);
                    return Conflict(
                        "The approval policy changed since this request. Refresh the inbox and decide again.", http);
                }

                var comment = string.IsNullOrWhiteSpace(body.Comment) ? null : body.Comment.Trim();
                if (comment is { Length: > 1024 }) comment = comment[..1024];

                var decided = approval with
                {
                    Decision = decision == "approve" ? ApprovalDecision.Approved : ApprovalDecision.Rejected,
                    DecidedBy = subject,
                    DecidedByDisplayName = displayName,
                    DecidedAt = clock.GetUtcNow(),
                    Comment = comment,
                    PolicyFingerprint = fingerprint
                };
                // Conditional store transition: both administrators can pass the pending check above,
                // but only the request that still finds a pending row records the decision.
                var recorded = await runs.TryDecideApprovalAsync(decided.Id, tenant, decided.Decision,
                    subject, decided.DecidedAt!.Value, comment, fingerprint, ct, displayName);
                if (!recorded)
                {
                    // Conditional write lost: either another administrator decided first, or the run
                    // has not reached WaitingForApproval yet (still in the approval-creation window)
                    // or was cancelled/recovered. Report which, so the caller can retry coherently.
                    var latest = await runs.GetApprovalAsync(decided.Id, tenant, ct);
                    if (latest is null || latest.RunId != runId) return Results.NotFound();
                    if (latest.Decision != ApprovalDecision.Pending)
                        return Conflict("This approval has already been decided.", http);
                    return Conflict("The run is not waiting for approval yet. Refresh and try again.", http);
                }

                var decidedLabel = decided.Decision == ApprovalDecision.Approved ? "approved" : "rejected";
                AgentTelemetry.ApprovalsDecided.Add(1,
                    new KeyValuePair<string, object?>("decision", decidedLabel));
                AgentTelemetry.ApprovalDecisionDuration.Record(
                    (clock.GetUtcNow() - approval.CreatedAt).TotalSeconds,
                    new KeyValuePair<string, object?>("decision", decidedLabel));

                // Persist the durable action intent before the worker resumes or any request is sent.
                // It is bound to this approval, exact arguments/hash, policy fingerprint and a stable
                // operation ID; the runner must claim it atomically before dispatch.
                if (decided.Decision == ApprovalDecision.Approved)
                {
                    var intentAt = clock.GetUtcNow();
                    await runs.EnsureActionAsync(new ActionRecord(
                        Guid.NewGuid(), decided.RunId, tenant, decided.Id, decided.ToolName,
                        decided.Arguments, decided.ArgumentsHash, fingerprint,
                        ActionExecutionState.ApprovedNotStarted, intentAt, UpdatedAt: intentAt), ct);
                }

                var pendingRun = await runs.GetRunAsync(runId, tenant, ct);
                if (pendingRun is null) return Results.NotFound();

                if (settings.QueueRuns)
                {
                    // The rest of the plan belongs on the worker, not on the approver's request: a slow
                    // plan must not hold the click open, and a closed tab must not cancel a call that was
                    // just approved. The worker resumes with the approval already recorded.
                    if (!await runs.TryRequeueForResumeAsync(runId, tenant, clock.GetUtcNow(), ct))
                    {
                        await audit.RecordAsync(tenant, subject, displayName, "agent.approval." + decision, "agent-run",
                            runId.ToString(),
                            $"tool={approval.ToolName};environment={policy.Environment};rule={policy.Rule};policy={policyLabel};run_status=not_waiting",
                            http.TraceIdentifier, ct);
                        return Conflict("The run is no longer waiting for approval.", http);
                    }

                    await audit.RecordAsync(tenant, subject, displayName, "agent.approval." + decision, "agent-run",
                        runId.ToString(),
                        $"tool={approval.ToolName};environment={policy.Environment};rule={policy.Rule};policy={policyLabel};run_status=Queued",
                        http.TraceIdentifier, ct);
                    return Results.Accepted($"/api/agent/runs/{runId}",
                        ToResponse(pendingRun with { Status = AgentRunStatus.Queued }));
                }

                // Inline resume keeps the requester's stored scope, not the approver's: deciding a call
                // must not widen what the rest of the run may read. Runs created before the snapshot
                // existed fall back to the caller's scope.
                var resumeScope = pendingRun.ScopeUserIds is null
                    ? RequestScope.From(user)
                    : pendingRun.ToAccessScope();
                var run = await runner.ResumeAsync(runId, pendingRun.CreatedBy, resumeScope, ct);
                await audit.RecordAsync(tenant, subject, displayName, "agent.approval." + decision, "agent-run", runId.ToString(),
                    $"tool={approval.ToolName};environment={policy.Environment};rule={policy.Rule};policy={policyLabel};run_status={run.Status}",
                    http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(run));
            });

        return app;
    }

    public sealed record RunCountResponse(int Total);

    /// <summary>
    /// Filters shared by the run list and its count, parsed once so a page and its total always
    /// describe the same set of runs. Employees see their own runs; administrators see the tenant's.
    /// The end date is inclusive, so it becomes an exclusive bound at the next midnight in UTC.
    /// </summary>
    private sealed record RunFilter(
        AgentRunStatus? Status, DateTimeOffset? CreatedFrom, DateTimeOffset? CreatedBefore)
    {
        public IResult? Error { get; init; }

        public static RunFilter Parse(string? status, DateOnly? from, DateOnly? to)
        {
            AgentRunStatus? statusFilter = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                // Match a declared name only: Enum.TryParse would also accept numeric values.
                var name = Enum.GetNames<AgentRunStatus>().FirstOrDefault(candidate =>
                    string.Equals(candidate, status.Trim(), StringComparison.OrdinalIgnoreCase));
                if (name is null)
                    return new RunFilter(null, null, null)
                    {
                        Error = Results.ValidationProblem(new Dictionary<string, string[]>
                        {
                            ["status"] =
                            [
                                $"Unknown run status. Use one of: {string.Join(", ", Enum.GetNames<AgentRunStatus>())}."
                            ]
                        })
                    };
                statusFilter = Enum.Parse<AgentRunStatus>(name);
            }

            if (from is not null && to is not null && from > to)
                return new RunFilter(statusFilter, null, null)
                {
                    Error = Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["to"] = ["The end date must not be before the start date."]
                    })
                };

            return new RunFilter(statusFilter,
                from is null ? null : new DateTimeOffset(from.Value.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                to is null
                    ? null
                    : new DateTimeOffset(to.Value.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero));
        }

        public AgentRunQuery Query(AccessScope scope, string subject, bool Shared = false, int Take = 20, int Skip = 0) =>
            Shared
                ? new(CreatedBy: null, Status: Status, CreatedFrom: CreatedFrom, CreatedBefore: CreatedBefore,
                    Take: Take, Skip: Skip, SharedWithGroups: scope.Groups.ToArray())
                : new(CreatedBy: scope.IsAdministrator ? null : subject, Status: Status,
                    CreatedFrom: CreatedFrom, CreatedBefore: CreatedBefore, Take: Take, Skip: Skip);
    }

    /// <summary>Owner, tenant administrator, or a member of a team the owner shared the run with.</summary>
    private static bool CanView(AgentRun run, AccessScope scope, string subject) =>
        scope.IsAdministrator || run.CreatedBy == subject ||
        (run.SharedGroups is { Length: > 0 } shared && shared.Any(scope.Groups.Contains));

    private static IResult Conflict(string detail, HttpContext http) =>
        Results.Conflict(new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "Conflict",
            Detail = detail,
            Extensions = { ["traceId"] = http.TraceIdentifier }
        });

    private static AgentRunResponse ToResponse(AgentRun run) => new(
        run.Id, run.Status.ToString(), run.Goal, run.Answer, run.FailureReason, run.StepsUsed, run.MaxSteps,
        run.CreatedBy, run.CreatedAt, run.CompletedAt, run.SharedGroups ?? [],
        run.Model, run.PlaybookId, run.PlaybookName, run.PlaybookVersion,
        run.Playbook is null ? null : PlaybookService.SnapshotJson(run.Playbook),
        run.CreatedByDisplayName);

    private static AgentStepResponse ToResponse(AgentStep step) => new(
        step.Id, step.Sequence, step.Kind.ToString(), step.Summary, step.ToolName, step.ToolArguments,
        step.ToolResult, step.CreatedAt);

    private static ApprovalResponse ToResponse(ApprovalRequest approval) => new(
        approval.Id, approval.RunId, approval.ToolName, approval.Arguments, approval.RequestedBy,
        approval.Decision.ToString(), approval.CreatedAt, approval.DecidedBy, approval.DecidedAt, approval.Comment,
        approval.ExecutedAt, approval.RequestedByDisplayName, approval.DecidedByDisplayName);

    private static ActionResponse ToResponse(ActionRecord action) => new(
        action.Id, action.OperationId, action.ApprovalId, action.ToolName, action.State.ToString(),
        action.CreatedAt, action.DispatchStartedAt, action.CompletedAt, action.ResultSummary,
        action.Reconciliation is null
            ? null
            : new ActionReconciliationResponse(
                action.Reconciliation.StateObserved,
                action.Reconciliation.RequestedStateObserved,
                action.Reconciliation.Summary,
                action.Reconciliation.Source,
                action.Reconciliation.ObservedAt,
                action.Reconciliation.DesiredReplicas,
                action.Reconciliation.ReadyReplicas));

    private static ApprovalContextResponse ToContext(ApprovalContext context) => new(
        context.Approval.Id, context.Approval.RunId, context.Run.Goal, context.Approval.ToolName,
        context.DisplayArguments, context.Approval.RequestedBy, context.Approval.CreatedAt,
        context.ExpiresAt, context.SecondsUntilExpiry, context.Impact, context.Reversible,
        context.PriorTools,
        context.Evidence.Select(item => new ApprovalEvidenceResponse(item.Kind, item.Title, item.Detail)).ToArray(),
        context.Approval.Decision.ToString(), context.Approval.DecidedBy, context.Approval.DecidedAt,
        context.Approval.Comment, context.Approval.ExecutedAt,
        context.PolicyEnvironment, context.PolicyRule, context.PolicySummary, context.PolicyAllowed,
        context.PolicyReason, context.Approval.RequestedByDisplayName, context.Approval.DecidedByDisplayName);
}
