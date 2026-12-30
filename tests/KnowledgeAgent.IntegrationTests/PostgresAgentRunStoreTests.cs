using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.IntegrationTests;

/// <summary>
/// PostgreSQL-backed store tests. The lane runs only when KNOWLEDGE_TEST_POSTGRES is set to a
/// disposable test database connection string, for example:
/// Host=localhost;Port=5433;Database=knowledge_test;Username=knowledge;Password=local-development-only
/// Without that variable each test returns early, so the normal suite stays dependency-free.
/// </summary>
public sealed class PostgresAgentRunStoreTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    private static string? Connection => Environment.GetEnvironmentVariable("KNOWLEDGE_TEST_POSTGRES");

    private static DbContextOptions<KnowledgeDbContext> Db(string connection) =>
        new DbContextOptionsBuilder<KnowledgeDbContext>().UseNpgsql(connection).Options;

    private static async Task ReadyAsync(string connection)
    {
        await using var db = new KnowledgeDbContext(Db(connection));
        await db.Database.MigrateAsync();
    }

    [Fact]
    public async Task ConditionalTransitionsOnlyUpdateMatchingStateAndKeepTerminalRuns()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        var tenant = $"tenant-pg-{Guid.NewGuid():N}";
        var runningId = Guid.NewGuid();
        var cancelledId = Guid.NewGuid();
        try
        {
            var run = new AgentRun(runningId, tenant, "alice", "check payments", AgentRunStatus.Running,
                StepsUsed: 0, MaxSteps: 8, CreatedAt: Now, UpdatedAt: Now,
                ScopeUserIds: ["alice"], SharedGroups: ["engineering"]);
            await store.SaveRunAsync(run, default);

            Assert.True(await store.TryUpdateProgressAsync(runningId, tenant, AgentRunStatus.Running,
                2, Now.AddSeconds(1), default));
            var progressed = await store.GetRunAsync(runningId, tenant, default);
            Assert.Equal(2, progressed!.StepsUsed);
            Assert.NotNull(progressed.SharedGroups);
            Assert.Equal(["engineering"], progressed.SharedGroups!);
            Assert.Equal(AgentRunStatus.Running, progressed.Status);

            Assert.True(await store.TryCompleteAsync(runningId, tenant, AgentRunStatus.Running,
                3, "final answer", Now.AddSeconds(2), Now.AddSeconds(2), default));
            Assert.False(await store.TryCompleteAsync(runningId, tenant, AgentRunStatus.Running,
                4, "second answer", Now.AddSeconds(3), Now.AddSeconds(3), default));
            Assert.False(await store.TryFailAsync(runningId, tenant, AgentRunStatus.Running,
                4, "too late", Now.AddSeconds(3), Now.AddSeconds(3), default));
            Assert.False(await store.TryUpdateProgressAsync(runningId, tenant, AgentRunStatus.Running,
                5, Now.AddSeconds(4), default));
            var completed = await store.GetRunAsync(runningId, tenant, default);
            Assert.Equal(AgentRunStatus.Completed, completed!.Status);
            Assert.Equal("final answer", completed.Answer);
            Assert.Equal(AgentRunStatus.Completed, completed.Status);

            var cancelled = new AgentRun(cancelledId, tenant, "alice", "cancel me", AgentRunStatus.Cancelled,
                StepsUsed: 1, MaxSteps: 8, CreatedAt: Now, UpdatedAt: Now, CompletedAt: Now,
                FailureReason: "cancelled_by_user");
            await store.SaveRunAsync(cancelled, default);

            Assert.False(await store.TryResumeAsync(cancelledId, tenant, Now.AddSeconds(5), default));
            Assert.False(await store.TryUpdateProgressAsync(cancelledId, tenant, AgentRunStatus.Running,
                2, Now.AddSeconds(5), default));
            Assert.False(await store.TryMarkWaitingAsync(cancelledId, tenant, AgentRunStatus.Running,
                2, Now.AddSeconds(5), default));
            Assert.False(await store.TryCompleteAsync(cancelledId, tenant, AgentRunStatus.Running,
                2, "answer", Now.AddSeconds(5), Now.AddSeconds(5), default));
            Assert.False(await store.TryFailAsync(cancelledId, tenant, AgentRunStatus.Running,
                2, "failed", Now.AddSeconds(5), Now.AddSeconds(5), default));
            var stillCancelled = await store.GetRunAsync(cancelledId, tenant, default);
            Assert.Equal(AgentRunStatus.Cancelled, stillCancelled!.Status);
            Assert.Equal("cancelled_by_user", stillCancelled.FailureReason);
        }
        finally
        {
            await CleanupAsync(connection, runningId, cancelledId);
        }
    }

    [Fact]
    public async Task CancelDuringToolExecutionIsNotUndoneByTheRunnerInPostgres()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        Guid? runId = null;
        var tool = new RaceTool("search_runbooks", async (context, ct) =>
        {
            runId = context.RunId;
            await new FreshStore(connection).CancelAsync(context.RunId, "tenant-a", "alice", Now, ct);
            return ToolResult.Ok("late observation");
        }, new ToolParameter("query", "string", "query"));
        var model = new ScriptedModel(
            ToolJson("search_runbooks", new() { ["query"] = "payments" }),
            AnswerJson("Should not run."));
        var runner = CreateRunner(store, [tool], model);
        try
        {
            var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Scope, default);

            Assert.Equal(AgentRunStatus.Cancelled, run.Status);
            Assert.Equal("cancelled_by_user", run.FailureReason);
            Assert.Equal(1, tool.Calls);
            Assert.Single(model.Requests);
            var stored = await store.GetRunAsync(run.Id, "tenant-a", default);
            Assert.Equal(AgentRunStatus.Cancelled, stored!.Status);
            Assert.Equal("cancelled_by_user", stored.FailureReason);
            var steps = await store.ListStepsAsync(run.Id, default);
            Assert.DoesNotContain(steps, step => step.Kind is AgentStepKind.Observation or AgentStepKind.Answer);
        }
        finally
        {
            if (runId is { } id) await CleanupAsync(connection, id);
        }
    }

    [Fact]
    public async Task RecoveryDuringToolExecutionIsNotUndoneByTheRunnerInPostgres()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        Guid? runId = null;
        var tool = new RaceTool("search_runbooks", async (context, ct) =>
        {
            runId = context.RunId;
            await new FreshStore(connection).FailStaleRunningAsync(
                Now.AddHours(1), "run_interrupted", Now, ct);
            return ToolResult.Ok("late observation");
        }, new ToolParameter("query", "string", "query"));
        var model = new ScriptedModel(
            ToolJson("search_runbooks", new() { ["query"] = "payments" }),
            AnswerJson("Should not run."));
        var runner = CreateRunner(store, [tool], model);
        try
        {
            var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Scope, default);

            Assert.Equal(AgentRunStatus.Failed, run.Status);
            Assert.Equal("run_interrupted", run.FailureReason);
            Assert.Equal(1, tool.Calls);
            Assert.Single(model.Requests);
            var stored = await store.GetRunAsync(run.Id, "tenant-a", default);
            Assert.Equal(AgentRunStatus.Failed, stored!.Status);
            Assert.Equal("run_interrupted", stored.FailureReason);
            var steps = await store.ListStepsAsync(run.Id, default);
            Assert.DoesNotContain(steps, step => step.Kind is AgentStepKind.Observation or AgentStepKind.Answer);
        }
        finally
        {
            if (runId is { } id) await CleanupAsync(connection, id);
        }
    }

    [Fact]
    public async Task LongRunningToolKeepsHeartbeatingAndSurvivesAConcurrentRecoverySweep()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        Guid? runId = null;
        var tool = new RaceTool("search_runbooks", async (context, ct) =>
        {
            runId = context.RunId;
            await Task.Delay(TimeSpan.FromMilliseconds(3500), ct);
            return ToolResult.Ok("slow observation");
        }, new ToolParameter("query", "string", "query"));
        var model = new ScriptedModel(
            ToolJson("search_runbooks", new() { ["query"] = "payments" }),
            AnswerJson("done"));
        var runner = new AgentRunner(store, new ToolRegistry([tool]), model,
            Options.Create(new AgentOptions
            {
                MaxSteps = 4, TimeoutSeconds = 30, MaxObservationChars = 2000,
                MaxGoalChars = 500, RunLeaseSeconds = 2
            }),
            TimeProvider.System, NullLogger<AgentRunner>.Instance);
        using var sweepStop = new CancellationTokenSource();
        var sweeps = 0;
        var recovered = 0;
        var sweepTask = Task.Run(async () =>
        {
            try
            {
                while (!sweepStop.IsCancellationRequested)
                {
                    await Task.Delay(300, sweepStop.Token);
                    var failures = await new FreshStore(connection).FailStaleRunningAsync(
                        DateTimeOffset.UtcNow.AddSeconds(-2), "run_interrupted", DateTimeOffset.UtcNow, sweepStop.Token);
                    Interlocked.Add(ref recovered, failures.Count);
                    Interlocked.Increment(ref sweeps);
                }
            }
            catch (OperationCanceledException) when (sweepStop.IsCancellationRequested)
            {
            }
        });
        try
        {
            var run = await runner.StartAsync(new StartAgentRun("investigate payments"), "alice", Scope, default);

            Assert.Equal(AgentRunStatus.Completed, run.Status);
            Assert.Equal("done", run.Answer);
            Assert.Equal(1, tool.Calls);
            Assert.Equal(0, Volatile.Read(ref recovered));
            Assert.True(Volatile.Read(ref sweeps) > 0, "recovery should sweep while the tool is still running");
            var stored = await store.GetRunAsync(run.Id, "tenant-a", default);
            Assert.Equal(AgentRunStatus.Completed, stored!.Status);
        }
        finally
        {
            sweepStop.Cancel();
            await sweepTask;
            if (runId is { } id) await CleanupAsync(connection, id);
        }
    }

    [Fact]
    public async Task RecoveryRaceKeepsALiveApprovalDecisionAndTerminalRunsCannotBeDecided()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        var tenant = $"tenant-pg-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var decidedRunId = Guid.NewGuid();
        var decidedApprovalId = Guid.NewGuid();
        var staleRunId = Guid.NewGuid();
        var staleApprovalId = Guid.NewGuid();
        var terminalRunId = Guid.NewGuid();
        var terminalApprovalId = Guid.NewGuid();
        try
        {
            await store.SaveRunAsync(new AgentRun(decidedRunId, tenant, "alice", "restart payments-api",
                AgentRunStatus.WaitingForApproval, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);
            await store.SaveApprovalAsync(new ApprovalRequest(decidedApprovalId, decidedRunId, tenant,
                "restart_service", "hash", "{}", "alice", ApprovalDecision.Pending, now), default);

            // A live decision lands first; a later sweep must not overwrite it as expired or rejected.
            Assert.True(await store.TryDecideApprovalAsync(decidedApprovalId, tenant, ApprovalDecision.Approved,
                "admin", now.AddSeconds(1), "checked", "fp", default));
            var expired = await store.ExpireStaleApprovalsAsync(now.AddMinutes(1), now.AddSeconds(2), 500, default);
            Assert.DoesNotContain(expired, approval => approval.Id == decidedApprovalId);
            var kept = await store.GetApprovalAsync(decidedApprovalId, tenant, default);
            Assert.Equal(ApprovalDecision.Approved, kept!.Decision);
            Assert.Equal("admin", kept.DecidedBy);
            Assert.Equal(AgentRunStatus.WaitingForApproval,
                (await store.GetRunAsync(decidedRunId, tenant, default))!.Status);

            // A decision while the run is still Running (the approval-creation window) is refused;
            // recovery then fails the stale run and voids its still-pending approval.
            await store.SaveRunAsync(new AgentRun(staleRunId, tenant, "alice", "restart payments-api",
                AgentRunStatus.Running, StepsUsed: 1, MaxSteps: 8, CreatedAt: now.AddMinutes(-10),
                UpdatedAt: now.AddMinutes(-10)), default);
            await store.SaveApprovalAsync(new ApprovalRequest(staleApprovalId, staleRunId, tenant,
                "restart_service", "hash", "{}", "alice", ApprovalDecision.Pending, now.AddMinutes(-10)), default);
            Assert.False(await store.TryDecideApprovalAsync(staleApprovalId, tenant, ApprovalDecision.Approved,
                "admin", now, null, "fp", default));
            var recovered = await store.FailStaleRunningAsync(now.AddSeconds(-1), "run_interrupted", now, default);
            Assert.Contains(recovered, run => run.Id == staleRunId);
            Assert.Equal(ApprovalDecision.Rejected,
                (await store.GetApprovalAsync(staleApprovalId, tenant, default))!.Decision);

            // A pending approval on a run that already reached a terminal state cannot be decided.
            await store.SaveRunAsync(new AgentRun(terminalRunId, tenant, "alice", "restart payments-api",
                AgentRunStatus.WaitingForApproval, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);
            await store.SaveApprovalAsync(new ApprovalRequest(terminalApprovalId, terminalRunId, tenant,
                "restart_service", "hash", "{}", "alice", ApprovalDecision.Pending, now), default);
            await using (var db = new KnowledgeDbContext(Db(connection)))
            {
                await db.AgentRuns.Where(run => run.Id == terminalRunId)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(run => run.Status, AgentRunStatus.Failed));
            }

            Assert.False(await store.TryDecideApprovalAsync(terminalApprovalId, tenant, ApprovalDecision.Approved,
                "admin", now, null, "fp", default));
            Assert.Equal(ApprovalDecision.Pending,
                (await store.GetApprovalAsync(terminalApprovalId, tenant, default))!.Decision);
        }
        finally
        {
            await CleanupAsync(connection, decidedRunId, staleRunId, terminalRunId);
        }
    }

    [Fact]
    public async Task DecisionIsRefusedWhileRunningAndResumeClaimsOnlyWaitingOrQueuedInPostgres()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        var tenant = $"tenant-pg-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        try
        {
            await store.SaveRunAsync(new AgentRun(runId, tenant, "alice", "scale payments-api",
                AgentRunStatus.Running, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);
            await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, tenant,
                "scale_deployment", "hash", "{}", "alice", ApprovalDecision.Pending, now), default);

            // Creation window: run is Running, approval exists. A decision and a resume must both
            // be refused by the conditional store transitions.
            Assert.False(await store.TryDecideApprovalAsync(approvalId, tenant, ApprovalDecision.Approved,
                "admin", now.AddSeconds(1), null, "fp", default));
            Assert.False(await store.TryResumeAsync(runId, tenant, now.AddSeconds(1), default));
            Assert.Equal(AgentRunStatus.Running, (await store.GetRunAsync(runId, tenant, default))!.Status);
            Assert.Equal(ApprovalDecision.Pending,
                (await store.GetApprovalAsync(approvalId, tenant, default))!.Decision);

            // Once the runner parks the run, exactly one driver can claim it and the decision lands.
            Assert.True(await store.TryMarkWaitingAsync(runId, tenant, AgentRunStatus.Running, 1,
                now.AddSeconds(2), default));
            Assert.True(await store.TryDecideApprovalAsync(approvalId, tenant, ApprovalDecision.Approved,
                "admin", now.AddSeconds(3), "ok", "fp", default));
            Assert.True(await store.TryResumeAsync(runId, tenant, now.AddSeconds(4), default));
            Assert.False(await store.TryResumeAsync(runId, tenant, now.AddSeconds(5), default));
            Assert.Equal(AgentRunStatus.Running, (await store.GetRunAsync(runId, tenant, default))!.Status);
        }
        finally
        {
            await CleanupAsync(connection, runId);
        }
    }

    [Fact]
    public async Task ConcurrentDecisionAndMarkWaitingKeepRunAndApprovalConsistentInPostgres()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        var tenant = $"tenant-pg-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var runIds = new List<Guid>();
        try
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var runId = Guid.NewGuid();
                var approvalId = Guid.NewGuid();
                runIds.Add(runId);
                await store.SaveRunAsync(new AgentRun(runId, tenant, "alice", "scale payments-api",
                    AgentRunStatus.Running, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);
                await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, tenant,
                    "scale_deployment", "hash", "{}", "alice", ApprovalDecision.Pending, now), default);

                var decision = store.TryDecideApprovalAsync(approvalId, tenant, ApprovalDecision.Approved,
                    "admin", now.AddSeconds(1), null, "fp", default);
                var waiting = store.TryMarkWaitingAsync(runId, tenant, AgentRunStatus.Running, 1,
                    now.AddSeconds(1), default);
                await Task.WhenAll(decision, waiting);

                Assert.True(await waiting);
                var storedRun = await store.GetRunAsync(runId, tenant, default);
                var storedApproval = await store.GetApprovalAsync(approvalId, tenant, default);
                Assert.Equal(AgentRunStatus.WaitingForApproval, storedRun!.Status);
                // Either the decision landed after the run parked, or it was refused while Running.
                // Never an Approved approval on a run that was still Running at decision time.
                if (await decision)
                    Assert.Equal(ApprovalDecision.Approved, storedApproval!.Decision);
                else
                    Assert.Equal(ApprovalDecision.Pending, storedApproval!.Decision);
            }
        }
        finally
        {
            await CleanupAsync(connection, [.. runIds]);
        }
    }

    [Fact]
    public async Task DurableActionIntentIsClaimedOnceAndNeverResetAfterDispatchInPostgres()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        var tenant = $"tenant-pg-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        const string fingerprint = "fp-pg-action";
        const string arguments = """{"replicas":"3","service":"payments-api"}""";
        try
        {
            await store.SaveRunAsync(new AgentRun(runId, tenant, "alice", "scale payments-api",
                AgentRunStatus.WaitingForApproval, StepsUsed: 1, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);
            await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, tenant,
                "scale_deployment", "hash", arguments, "alice", ApprovalDecision.Pending, now), default);
            Assert.True(await store.TryDecideApprovalAsync(approvalId, tenant, ApprovalDecision.Approved,
                "admin", now.AddSeconds(1), "ok", fingerprint, default));

            var intent = new ActionRecord(actionId, runId, tenant, approvalId, "scale_deployment", arguments,
                "hash", fingerprint, ActionExecutionState.ApprovedNotStarted, now.AddSeconds(2),
                UpdatedAt: now.AddSeconds(2));
            Assert.Equal(actionId, (await store.EnsureActionAsync(intent, default)).Id);
            var duplicate = await new FreshStore(connection).EnsureActionAsync(
                intent with { Id = Guid.NewGuid(), CreatedAt = now.AddSeconds(2) }, default);
            Assert.Equal(actionId, duplicate.Id);

            // Concurrent workers race to claim one approved operation. Exactly one may dispatch.
            var attempts = Enumerable.Range(0, 8)
                .Select(_ => new FreshStore(connection).TryClaimActionAsync(
                    actionId, tenant, fingerprint, now.AddSeconds(3), default))
                .ToArray();
            var claims = await Task.WhenAll(attempts);
            Assert.Equal(1, claims.Count(claim => claim is not null));

            var stored = Assert.Single(await store.ListActionsAsync(runId, default));
            Assert.Equal(ActionExecutionState.DispatchStarted, stored.State);
            Assert.NotNull(stored.DispatchStartedAt);
            var approval = await store.GetApprovalAsync(approvalId, tenant, default);
            Assert.NotNull(approval!.ExecutedAt);

            // A late claim loses. Re-ensuring the intent returns the durable claimed record and
            // never writes ApprovedNotStarted back; closing an unstarted action also loses.
            Assert.Null(await store.TryClaimActionAsync(actionId, tenant, fingerprint, now.AddSeconds(4), default));
            var lateIntent = await store.EnsureActionAsync(
                intent with { Id = Guid.NewGuid(), CreatedAt = now.AddSeconds(5) }, default);
            Assert.Equal(actionId, lateIntent.Id);
            Assert.Equal(ActionExecutionState.DispatchStarted, lateIntent.State);
            Assert.False(await store.TryCloseUnstartedActionAsync(
                actionId, tenant, "must not close a dispatch", now.AddSeconds(6), default));

            Assert.True(await store.TryCompleteActionAsync(actionId, tenant,
                ActionExecutionState.OutcomeUnknown, "The response was lost after dispatch.",
                new ActionReconciliationEvidence(true, true, "Deployment reports desired=3 and ready=2.",
                    "Kubernetes deployment read (read-only)", now.AddSeconds(7), 3, 2),
                now.AddSeconds(7), default));
            Assert.False(await store.TryCompleteActionAsync(actionId, tenant,
                ActionExecutionState.ConfirmedSuccess, "duplicate writer", null, now.AddSeconds(8), default));
            Assert.Null(await store.TryClaimActionAsync(actionId, tenant, fingerprint, now.AddSeconds(9), default));
            var terminal = Assert.Single(await store.ListActionsAsync(runId, default));
            Assert.Equal(ActionExecutionState.OutcomeUnknown, terminal.State);
            Assert.True(terminal.Reconciliation!.RequestedStateObserved);
            Assert.Equal(3, terminal.Reconciliation.DesiredReplicas);
            Assert.Equal(2, terminal.Reconciliation.ReadyReplicas);
        }
        finally
        {
            await CleanupAsync(connection, runId);
        }
    }

    [Fact]
    public async Task RecoveryRaceAfterDispatchReconcilesWithoutRedispatchingInPostgres()
    {
        var connection = Connection;
        if (string.IsNullOrWhiteSpace(connection)) return;
        await ReadyAsync(connection);
        var store = new FreshStore(connection);
        var tenant = $"tenant-pg-{Guid.NewGuid():N}";
        var now = DateTimeOffset.UtcNow;
        var runId = Guid.NewGuid();
        var approvalId = Guid.NewGuid();
        var actionId = Guid.NewGuid();
        const string fingerprint = "fp-pg-recovery";
        const string arguments = """{"replicas":"3","service":"payments-api"}""";
        var tool = new ReconcileOnlyTool(now);
        var audit = new SharedAuditLog();
        var options = Options.Create(new AgentOptions { RunLeaseSeconds = 300 });
        var recoveryOne = new AgentRunRecovery(new FreshStore(connection), audit, options,
            new FixedClock(now), NullLogger<AgentRunRecovery>.Instance, new ToolRegistry([tool]));
        var recoveryTwo = new AgentRunRecovery(new FreshStore(connection), audit, options,
            new FixedClock(now), NullLogger<AgentRunRecovery>.Instance, new ToolRegistry([tool]));
        try
        {
            await store.SaveRunAsync(new AgentRun(runId, tenant, "alice", "scale payments-api",
                AgentRunStatus.WaitingForApproval, StepsUsed: 2, MaxSteps: 8,
                CreatedAt: now.AddMinutes(-30), UpdatedAt: now.AddMinutes(-20)), default);
            await store.SaveApprovalAsync(new ApprovalRequest(approvalId, runId, tenant,
                "scale_deployment", "hash", arguments, "alice", ApprovalDecision.Pending,
                now.AddMinutes(-25)), default);
            Assert.True(await store.TryDecideApprovalAsync(approvalId, tenant, ApprovalDecision.Approved,
                "admin", now.AddMinutes(-24), "ok", fingerprint, default));
            var intent = await store.EnsureActionAsync(new ActionRecord(actionId, runId, tenant, approvalId,
                "scale_deployment", arguments, "hash", fingerprint,
                ActionExecutionState.ApprovedNotStarted, now.AddMinutes(-23), UpdatedAt: now.AddMinutes(-23)), default);
            Assert.NotNull(await store.TryClaimActionAsync(
                intent.Id, tenant, fingerprint, now.AddMinutes(-22), default));

            // The run was left Running and stale by a crashed worker after dispatch started. The
            // target state was changed before the crash, but no result was persisted.
            await store.SaveRunAsync(new AgentRun(runId, tenant, "alice", "scale payments-api",
                AgentRunStatus.Running, StepsUsed: 2, MaxSteps: 8,
                CreatedAt: now.AddMinutes(-30), UpdatedAt: now.AddMinutes(-10),
                ScopeUserIds: ["alice"]), default);

            var counts = await Task.WhenAll(
                recoveryOne.RecoverStaleAsync(default), recoveryTwo.RecoverStaleAsync(default));

            Assert.Equal(1, counts.Sum());
            Assert.Equal(0, tool.Writes);
            Assert.True(tool.Reconciliations >= 1);
            var failed = await store.GetRunAsync(runId, tenant, default);
            Assert.Equal(AgentRunStatus.Failed, failed!.Status);
            Assert.Equal(AgentRunRecovery.InterruptedFailureReason, failed.FailureReason);
            var action = Assert.Single(await store.ListActionsAsync(runId, default));
            Assert.Equal(ActionExecutionState.OutcomeUnknown, action.State);
            Assert.True(action.Reconciliation!.StateObserved);
            Assert.True(action.Reconciliation.RequestedStateObserved);
            Assert.Equal(3, action.Reconciliation.DesiredReplicas);
            Assert.Equal(2, action.Reconciliation.ReadyReplicas);
            var steps = await store.ListStepsAsync(runId, default);
            var outcome = Assert.Single(steps, step => step.Kind == AgentStepKind.ActionOutcome);
            Assert.Contains("Outcome unknown", outcome.Summary);
            Assert.Contains("Recovery did not resend the write", outcome.Summary, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(audit.Entries, entry => entry.Action == "agent.action.recovered");

            var reconciliations = tool.Reconciliations;
            var audits = audit.Entries.Count;
            Assert.Equal(0, await recoveryOne.RecoverStaleAsync(default));
            Assert.Equal(reconciliations, tool.Reconciliations);
            Assert.Equal(audits, audit.Entries.Count);
            Assert.Equal(0, tool.Writes);
            Assert.Single(await store.ListStepsAsync(runId, default),
                step => step.Kind == AgentStepKind.ActionOutcome);
        }
        finally
        {
            await CleanupAsync(connection, runId);
        }
    }

    private static AgentRunner CreateRunner(
        IAgentRunStore store, IAgentTool[] tools, IAgentModel model) =>
        new(store, new ToolRegistry(tools), model,
            Options.Create(new AgentOptions
            {
                MaxSteps = 4, TimeoutSeconds = 30, MaxObservationChars = 2000,
                MaxGoalChars = 500, RunLeaseSeconds = 300
            }),
            new FixedClock(Now), NullLogger<AgentRunner>.Instance);

    private static string ToolJson(string name, Dictionary<string, string> arguments) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "next step", action = "tool", tool = name, arguments });

    private static string AnswerJson(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private static async Task CleanupAsync(string connection, params Guid[] runIds)
    {
        if (runIds.Length == 0) return;
        await using var db = new KnowledgeDbContext(Db(connection));
        await db.AgentSteps.Where(x => runIds.Contains(x.RunId)).ExecuteDeleteAsync();
        await db.AgentActions.Where(x => runIds.Contains(x.RunId)).ExecuteDeleteAsync();
        await db.AgentApprovals.Where(x => runIds.Contains(x.RunId)).ExecuteDeleteAsync();
        await db.AgentRuns.Where(x => runIds.Contains(x.Id)).ExecuteDeleteAsync();
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class ReconcileOnlyTool(DateTimeOffset now) : IAgentTool, IActionReconciler
    {
        private int _writes;
        private int _reconciliations;
        public int Writes => Volatile.Read(ref _writes);
        public int Reconciliations => Volatile.Read(ref _reconciliations);

        public ToolDescriptor Descriptor { get; } = new(
            "scale_deployment", "Scale one deployment.",
            [
                new ToolParameter("service", "string", "Deployment name."),
                new ToolParameter("replicas", "string", "Desired replicas.")
            ],
            RequiresApproval: true);

        public Task<ToolResult> InvokeAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref _writes);
            return Task.FromResult(ToolResult.Unknown("Recovery must never invoke the write tool."));
        }

        public Task<ActionReconciliationEvidence> ReconcileAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Interlocked.Increment(ref _reconciliations);
            return Task.FromResult(new ActionReconciliationEvidence(
                true, true,
                "Deployment 'payments-api' reports desired=3 and ready=2 after the ambiguous result.",
                "Kubernetes deployment read (read-only)", now, 3, 2));
        }
    }

    private sealed class SharedAuditLog : IAuditLog
    {
        private readonly object _gate = new();
        private readonly List<AuditEntry> _entries = [];

        public IReadOnlyList<AuditEntry> Entries
        {
            get { lock (_gate) return _entries.ToArray(); }
        }

        public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
            string? resourceId, string? detail, string? correlationId, CancellationToken ct)
        {
            lock (_gate)
            {
                _entries.Add(new AuditEntry(Guid.NewGuid(), actorId, action, resourceType, resourceId,
                    detail, correlationId, DateTimeOffset.UtcNow));
            }
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>(Entries.Take(take).ToArray());

        public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.CompletedTask;
    }

    private sealed class ScriptedModel(params string[] responses) : IAgentModel
    {
        private readonly Queue<string> _responses = new(responses);
        public List<AgentModelRequest> Requests { get; } = [];

        public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            if (_responses.Count == 0)
                throw new InvalidOperationException("The scripted model ran out of responses.");
            return Task.FromResult(new AgentModelResponse(_responses.Dequeue(), "scripted-model"));
        }
    }

    private sealed class RaceTool(
        string name, Func<ToolInvocationContext, CancellationToken, Task<ToolResult>> invoke,
        params ToolParameter[] parameters) : IAgentTool
    {
        public ToolDescriptor Descriptor { get; } =
            new(name, $"{name} description", parameters, RequiresApproval: false);
        public int Calls { get; private set; }

        public async Task<ToolResult> InvokeAsync(
            IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
        {
            Calls++;
            return await invoke(context, ct);
        }
    }

    /// <summary>Uses one fresh DbContext per call so runner writes and the racing cancel/recovery are separate connections.</summary>
    private sealed class FreshStore : IAgentRunStore
    {
        private readonly string _connection;

        public FreshStore(string connection) => _connection = connection;

        private KnowledgeDbContext NewDb() =>
            new(new DbContextOptionsBuilder<KnowledgeDbContext>().UseNpgsql(_connection).Options);

        private async Task<T> Use<T>(Func<PostgresAgentRunStore, Task<T>> action)
        {
            await using var db = NewDb();
            return await action(new PostgresAgentRunStore(db));
        }

        private async Task Use(Func<PostgresAgentRunStore, Task> action)
        {
            await using var db = NewDb();
            await action(new PostgresAgentRunStore(db));
        }

        public Task SaveRunAsync(AgentRun run, CancellationToken ct) =>
            Use(store => store.SaveRunAsync(run, ct));
        public Task<AgentRun?> GetRunAsync(Guid id, string tenantId, CancellationToken ct) =>
            Use(store => store.GetRunAsync(id, tenantId, ct));
        public Task<AgentRunState?> GetRunStateAsync(Guid id, string tenantId, CancellationToken ct) =>
            Use(store => store.GetRunStateAsync(id, tenantId, ct));
        public Task AppendStepAsync(AgentStep step, CancellationToken ct) =>
            Use(store => store.AppendStepAsync(step, ct));
        public Task<int> MaxStepSequenceAsync(Guid runId, CancellationToken ct) =>
            Use(store => store.MaxStepSequenceAsync(runId, ct));
        public Task<bool> TryAppendStepAsync(AgentStep step, CancellationToken ct) =>
            Use(store => store.TryAppendStepAsync(step, ct));
        public Task<IReadOnlyList<AgentStep>> ListStepsAsync(Guid runId, CancellationToken ct) =>
            Use(store => store.ListStepsAsync(runId, ct));
        public Task<IReadOnlyList<AgentStep>> ListStepsAfterAsync(Guid runId, int afterSequence, CancellationToken ct) =>
            Use(store => store.ListStepsAfterAsync(runId, afterSequence, ct));
        public Task<ActionRecord> EnsureActionAsync(ActionRecord action, CancellationToken ct) =>
            Use(store => store.EnsureActionAsync(action, ct));
        public Task<ActionRecord?> GetLatestActionAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
            Use(store => store.GetLatestActionAsync(approvalId, tenantId, ct));
        public Task<IReadOnlyList<ActionRecord>> ListActionsAsync(Guid runId, CancellationToken ct) =>
            Use(store => store.ListActionsAsync(runId, ct));
        public Task<ActionRecord?> TryClaimActionAsync(Guid actionId, string tenantId, string expectedPolicyFingerprint,
            DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.TryClaimActionAsync(actionId, tenantId, expectedPolicyFingerprint, now, ct));
        public Task<bool> TryCompleteActionAsync(Guid actionId, string tenantId, ActionExecutionState state,
            string resultSummary, ActionReconciliationEvidence? reconciliation, DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.TryCompleteActionAsync(actionId, tenantId, state, resultSummary, reconciliation, now, ct));
        public Task<bool> TryCloseUnstartedActionAsync(Guid actionId, string tenantId, string reason,
            DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.TryCloseUnstartedActionAsync(actionId, tenantId, reason, now, ct));
        public Task<IReadOnlyList<ActionRecord>> ListOrphanedDispatchedActionsAsync(int take, CancellationToken ct) =>
            Use(store => store.ListOrphanedDispatchedActionsAsync(take, ct));
        public Task SaveApprovalAsync(ApprovalRequest request, CancellationToken ct) =>
            Use(store => store.SaveApprovalAsync(request, ct));
        public Task<ApprovalRequest?> FindApprovalAsync(Guid runId, string toolName, string argumentsHash, CancellationToken ct) =>
            Use(store => store.FindApprovalAsync(runId, toolName, argumentsHash, ct));
        public Task<ApprovalRequest?> GetLatestApprovalAsync(Guid runId, CancellationToken ct) =>
            Use(store => store.GetLatestApprovalAsync(runId, ct));
        public Task<IReadOnlyList<AgentRun>> ListRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
            Use(store => store.ListRunsAsync(tenantId, query, ct));
        public Task<int> CountRunsAsync(string tenantId, AgentRunQuery query, CancellationToken ct) =>
            Use(store => store.CountRunsAsync(tenantId, query, ct));
        public Task<IReadOnlyList<ApprovalRequest>> ListApprovalsAsync(Guid runId, CancellationToken ct) =>
            Use(store => store.ListApprovalsAsync(runId, ct));
        public Task<IReadOnlyList<ApprovalRequest>> ListPendingApprovalsAsync(string tenantId, int take, CancellationToken ct) =>
            Use(store => store.ListPendingApprovalsAsync(tenantId, take, ct));
        public Task<ApprovalRequest?> GetApprovalAsync(Guid approvalId, string tenantId, CancellationToken ct) =>
            Use(store => store.GetApprovalAsync(approvalId, tenantId, ct));
        public Task<bool> TryDecideApprovalAsync(Guid approvalId, string tenantId, ApprovalDecision decision,
            string decidedBy, DateTimeOffset decidedAt, string? comment, string? policyFingerprint, CancellationToken ct) =>
            Use(store => store.TryDecideApprovalAsync(approvalId, tenantId, decision, decidedBy, decidedAt, comment, policyFingerprint, ct));
        public Task<bool> TryRejectPendingApprovalAsync(Guid approvalId, string tenantId, DateTimeOffset decidedAt,
            string comment, CancellationToken ct) =>
            Use(store => store.TryRejectPendingApprovalAsync(approvalId, tenantId, decidedAt, comment, ct));
        public Task<bool> TryRequeueForResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.TryRequeueForResumeAsync(id, tenantId, now, ct));
        public Task<bool> TryResumeAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.TryResumeAsync(id, tenantId, now, ct));
        public Task<bool> TryUpdateProgressAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
            int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct) =>
            Use(store => store.TryUpdateProgressAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct));
        public Task<bool> TryMarkWaitingAsync(Guid id, string tenantId, AgentRunStatus expectedStatus,
            int stepsUsed, DateTimeOffset updatedAt, CancellationToken ct) =>
            Use(store => store.TryMarkWaitingAsync(id, tenantId, expectedStatus, stepsUsed, updatedAt, ct));
        public Task<bool> TryCompleteAsync(Guid id, string tenantId, AgentRunStatus expectedStatus, int stepsUsed,
            string answer, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct) =>
            Use(store => store.TryCompleteAsync(id, tenantId, expectedStatus, stepsUsed, answer, updatedAt, completedAt, ct));
        public Task<bool> TryFailAsync(Guid id, string tenantId, AgentRunStatus expectedStatus, int stepsUsed,
            string failureReason, DateTimeOffset updatedAt, DateTimeOffset completedAt, CancellationToken ct) =>
            Use(store => store.TryFailAsync(id, tenantId, expectedStatus, stepsUsed, failureReason, updatedAt, completedAt, ct));
        public Task<IReadOnlyList<AgentRun>> FailStaleRunningAsync(DateTimeOffset staleBefore, string failureReason,
            DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.FailStaleRunningAsync(staleBefore, failureReason, now, ct));
        public Task<bool> TouchRunningAsync(Guid id, string tenantId, DateTimeOffset updatedAt, CancellationToken ct) =>
            Use(store => store.TouchRunningAsync(id, tenantId, updatedAt, ct));
        public Task<AgentRun?> SetSharedGroupsAsync(Guid id, string tenantId, string createdBy, string[] groups, CancellationToken ct) =>
            Use(store => store.SetSharedGroupsAsync(id, tenantId, createdBy, groups, ct));
        public Task<AgentRun?> CancelAsync(Guid id, string tenantId, string? createdBy, DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.CancelAsync(id, tenantId, createdBy, now, ct));
        public Task<int> PurgeFinishedAsync(DateTimeOffset olderThan, CancellationToken ct) =>
            Use(store => store.PurgeFinishedAsync(olderThan, ct));
        public Task<IReadOnlyList<ApprovalRequest>> ExpireStaleApprovalsAsync(DateTimeOffset issuedBefore,
            DateTimeOffset now, int take, CancellationToken ct) =>
            Use(store => store.ExpireStaleApprovalsAsync(issuedBefore, now, take, ct));
        public Task<AgentBacklog> GetBacklogAsync(DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.GetBacklogAsync(now, ct));
        public Task<AgentRun?> TryClaimQueuedAsync(DateTimeOffset now, CancellationToken ct) =>
            Use(store => store.TryClaimQueuedAsync(now, ct));
    }
}
