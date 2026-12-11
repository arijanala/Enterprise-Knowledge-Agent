# Next steps — session handoff

Started 2026-12-10 with a session that ran the stack against real Docker infrastructure, fixed the
things that broke, and reviewed the code; updated 2026-12-11 when the review findings below were
fixed. Read this first when resuming; everything below was checked against the working tree at the
time of writing.

## Where the project stands

- Branch `main`, tip `a6b70dd Make approvals, leases, streaming and rate limits safe past one
  replica`, clean tree.
- **All 162 tests pass** (`dotnet test EnterpriseKnowledgeAgent.sln -c Release`): 122 unit,
  24 security, 10 integration, 6 evaluation. No skips.
- The full stack runs from `./run.ps1` with all 10 containers healthy; it was rebuilt and restarted
  on 2026-12-11, so the containers run the fixed code.
- Findings 1 to 7 below are fixed; the status note under "Code review — findings" lists the tests
  that now cover them.

Verified live on 2026-12-11, on the rebuilt stack with the real model (`opencode/big-pickle`):

- A queued run reached `WaitingForApproval`; approving it answered `202` in 0.25 s with
  `run_status=Queued`, the worker claimed the run again about a second later and completed it, and
  `restart_service` appears exactly once in the trajectory (one `ToolCall`, one `Observation`, one
  `executedAt`). Deciding the same approval a second time answered `409`.
- Rate limits are shared: two API replicas from the same image, 12 alternating requests from
  `alice` with a rejected short goal. Requests 1–10 passed the limiter (the endpoint answered
  `400`), 11 and 12 answered `429` from the one Redis counter, with `Retry-After` taken from the
  key's TTL.

Verified live on 2026-12-10, with the real model (`opencode/big-pickle`):

- A queued run went `Queued → Running → Completed` in 8 steps; the SSE stream replayed the
  trajectory correctly.
- The approval gate paused a run at `WaitingForApproval`; approving as `admin` executed
  `restart_service` exactly once and the run completed.
- A guardrail rejected an invalid severity, the model self-corrected, and the run finished.
- Document upload → `Ready` → delete → `204`.
- Clean slate (`-Stop -RemoveVolumes`) migrated 6 migrations, seeded 4 documents and 3 services.
- Restart round-trip kept documents, runs, the realm and console password changes.
- Prometheus now keeps its TSDB across a recreate (same `minTime`, series grew), and the two
  orphaned anonymous volumes from before the fix were removed.

Checked in a real browser on 2026-12-11 (installed Chrome driven by `puppeteer-core`, headless):
signing in through Keycloak as `admin`, opening the run page and clicking Approve took the run from
`WaitingForApproval` to `Queued`; the worker executed `restart_service` exactly once; and the page
live-updated to the final state without a manual reload. Forcing every event-stream request back to
`after=0`, so the stream replayed steps the table already showed, still left the rendered sequences
unique and contiguous. This check caught that the page's inline script had never executed at all —
the UI sends `script-src 'self'` — so the stream now lives in `wwwroot/js/run-stream.js`.

Still unverified: the CI image job in GitHub Actions (it has to run there once).

## How to pick this up

```powershell
# full stack (builds, migrates, waits for readiness)
powershell.exe -NoProfile -ExecutionPolicy Bypass -File ./run.ps1

# stop, keeping data / resetting everything
./run.ps1 -Stop
./run.ps1 -Stop -RemoveVolumes

# tests
dotnet test EnterpriseKnowledgeAgent.sln -c Release
```

| Service | URL | Notes |
| --- | --- | --- |
| UI | http://localhost:3101 | app login `admin` / `admin`; users `alice` / `alice` |
| API | http://localhost:6224 | `/health/ready`, `/metrics`, `/swagger` in Development |
| Worker | http://localhost:6225 | ingestion, outbox, retention |
| Keycloak console | http://localhost:8180/admin/master/console/ | `admin` / `local-development-only`, forces a password change |
| Prometheus | http://localhost:9190 | 15 alert rules |
| Grafana | http://localhost:3100 | 3 provisioned dashboards |
| Postgres | `localhost:5433` | `knowledge` / `knowledge` / `knowledge` |

API token for curl:

```bash
curl -s http://localhost:8180/realms/knowledge-agent/protocol/openid-connect/token \
  -d grant_type=password -d client_id=knowledge-cli \
  -d username=alice -d password=alice -d scope=openid
```

## Code review — findings

Ordered by how much damage the issue can do, not by effort.

> **Status (2026-12-11):** findings 1 to 5 and 7 are fixed, in the order suggested below. The event
> stream polls steps after its own cursor and a status-only projection, and rate-limit counters live
> in Redis so replicas share one budget. Finding 8's tests now exist: `AgentApprovalConcurrencyTests`,
> `AgentLeaseHeartbeatTests`, `AgentStreamCursorTests`, `DistributedRateLimiterTests` and
> `ApprovingAQueuedRunReturnsAcceptedAndTheWorkerCompletesIt`. Finding 6's image job builds the API
> image and waits for the container to report healthy, with `Authentication__RequireHttpsMetadata=false`
> set because the container has no Keycloak; the image itself defaults its document root to
> `/app/data/documents`. The notes under each heading are kept as written so the reasoning behind the
> fixes is still readable.

### 1. Approving a tool runs the rest of the plan inline on the admin's request — high

`src/KnowledgeAgent.Api/AgentEndpoints.cs` (approval handler, `await runner.ResumeAsync(...)`)
executes the remaining plan inside the `POST /approvals` request, even when `Agent:QueueRuns=true`
and the run itself was queued.

Consequences:

- The admin's request holds a model concurrency slot for up to `Agent:TimeoutSeconds` (120 s) plus
  delegations; the UI client allows 3 minutes, so a slow plan is a visible hang for the approver.
- If the approver closes the tab, `RequestAborted` cancels the plan. The privileged tool has
  already run and its approval is marked `ExecutedAt`, but the run is left `Running` and the
  recovery sweep later fails it as `run_interrupted` — an executed action attached to a failed run.
- Two replicas see different latency depending on which one got the click.

Suggested fix: when `Agent:QueueRuns` is true, transition the run back to `Queued` after recording
the decision and let `QueuedAgentRunWorker` resume it (`ResumeAsync` already replays the approved
call via `ResumePendingCallAsync`). Return `202` so the UI keeps streaming instead of awaiting the
plan. Keep the inline path only for `QueueRuns=false`.

### 2. Two administrators can approve the same call twice — high

The approval handler reads `approval.Decision != Pending → 409`, then writes the decision with
`SaveApprovalAsync`, which is a plain load-and-save (`src/KnowledgeAgent.Infrastructure/AgentRunStore.cs`)
with no optimistic concurrency. Two admins clicking within the same window both see `Pending`, both
save `Approved`, and both resume the run — the "executed once" guarantee is enforced only by the
`ExecutedAt` check, which both requests can pass.

Suggested fix: decide with a conditional update
(`ExecuteUpdate ... WHERE Id = @id AND Decision = Pending`, or a `rowversion` on `AgentApprovalRow`)
and return `409` when 0 rows were affected. Then re-read before resuming. Add a regression test with
two concurrent decide calls.

### 3. The run lease can expire inside one delegation turn — medium

The heartbeat happens once per driving iteration, before the model call
(`AgentRunner.ExecuteCoreAsync`). A single iteration that delegates can then take
`OpenCode:TimeoutSeconds` (90 s) for the driving call plus three specialist calls
(`SubAgentMaxSteps = 3`, same timeout) with no heartbeat in between: ~360 s against a
`RunLeaseSeconds` of 300. Startup validation only enforces `RunLeaseSeconds > TimeoutSeconds`, so
this passes.

Effect is not a double execution (the sweep voids the pending approval, and the runner then treats
it as rejected), but it produces a spurious `agent.run.recovered` audit event and
`agent_runs_recovered_total` bump for a run that is still alive, and the run's final status
overwrites the failure afterwards.

Suggested fix: heartbeat inside `RunSubAgentAsync` per specialist turn, and before each tool
invocation. Cheap, and it makes the lease mean "no progress" again.

### 4. SSE reconnect replays steps already on the page — low

`src/KnowledgeAgent.Ui/Pages/Run.cshtml` captures `after` once at render time and never advances it,
and the API reads only `?after` — the browser's `Last-Event-ID` header is ignored. A dropped stream
therefore replays every step from page load, duplicating rows in the table (the stream is closed
correctly on `end`/`status`, so there is no reconnect loop).

Suggested fix: track the highest `sequence` seen client-side and either reconnect with the updated
`after` or drop steps whose sequence is already rendered; optionally have the endpoint honour
`Last-Event-ID` as a fallback. The comment in `AgentEndpoints.cs` currently claims `Last-Event-ID`
is used, so the code and the comment disagree.

### 5. SSE delivery cost is per open tab, per second — medium at scale

Each connection runs `ListStepsAsync` (full list, unfiltered) and `GetRunAsync` every second. There
is no cap on concurrent streams and no `after`-filtered query. Fine for a demo, wasteful for a
dashboard left open on a wall. Suggested fix: add an `afterSequence` parameter to the store query
and poll at 1–2 s with a cheap `UpdatedAt`/`Status` check first.

### 6. CI never builds the container image — medium

`.github/workflows/ci.yml` runs restore/build/test/migrations plus `docker compose config --quiet`.
The regression that actually broke `run.ps1` was inside the `Dockerfile` healthcheck (probe port
8080 vs published 8180), which no CI step would have caught. Suggested fix: add a job that builds
the API image and asserts `docker run ... /health/live` returns 200 on 8080, or move the probe into
the Compose-level healthcheck so `compose config` still can't see it.

### 7. Rate limits are per process — medium, already documented

`AddRateLimiter` uses `FixedWindowRateLimiter` in memory (`src/KnowledgeAgent.Api/Program.cs`), so
`N` replicas allow `N ×` the limit. `docs/security.md` lists this as a production checklist item;
it needs a distributed store (Redis is already in the stack) before scaling out.

### 8. Test gaps worth closing with the fixes above

- Concurrent approval decisions (finding 2).
- Approval of a queued run resuming on the worker rather than inline (finding 1).
- Lease behaviour with a slow delegation (finding 3).

## Suggested order for tomorrow

1. **Fix 2 (double approval), then 1 (queue the resume).** Both touch the approval handler; do them
   together so the endpoint is rewritten once. Acceptance: two concurrent approves produce one
   execution and one `409`; an approved queued run returns `202` and completes on the worker.
2. **Fix 3** (heartbeats in the sub-agent loop). Acceptance: an existing recovery test plus a new
   one where a slow specialist never triggers recovery.
3. **Fix 6** (CI builds the image). Acceptance: a deliberately broken healthcheck port fails CI.
4. **Fix 4** (SSE dedupe), then the `after`-filtered query from **5** if streaming matters.
5. Re-run the live smoke test below after any change to the approval path.

## Live smoke test (5 minutes)

```bash
TOKEN=$(curl -s http://localhost:8180/realms/knowledge-agent/protocol/openid-connect/token \
  -d grant_type=password -d client_id=knowledge-cli -d username=alice -d password=alice -d scope=openid \
  | sed 's/.*"access_token":"\([^"]*\)".*/\1/')
# queued run -> 202, then poll
curl -s -X POST http://localhost:6224/api/agent/runs -H "Authorization: Bearer $TOKEN" \
  -H 'Content-Type: application/json' \
  -d '{"goal":"Search the runbooks for the payment gateway outage and create an incident ticket"}'
# trajectory replay
curl -sN http://localhost:6224/api/agent/runs/<id>/events -H "Authorization: Bearer $TOKEN"
```

Then approve as `admin` in the UI and confirm the run resumes and `restart_service` appears exactly
once in the timeline.

## Gotchas on this machine

- Run PowerShell scripts via `powershell.exe -NoProfile -ExecutionPolicy Bypass -File ./run.ps1`.
- `curl` is native Windows: `-F file=@...` needs a repo-relative path, not `/tmp`.
- Python is not installed; keep every helper in PowerShell or bash.
- `UID` is readonly in this bash — use another variable name.
- Container logs are large; the run logs live in `data/run/` (gitignored).
- Prometheus history is now a named volume, so removing the anonymous leftovers again after a
  compose change is expected housekeeping, not a problem: `docker volume ls -qf dangling=true`.

## Open questions for the user

- Do the Jira/webhook/health integrations need to be turned on for a real demo, or do simulated
  ticket side effects stay the default?
- Is single-replica the target for now (rate limits, SSE polling, in-process queue worker), or
  should the distributed paths be finished next?
- Should `docs/security.md` "Known limits" be updated once finding 1 lands, or after the whole
  batch is reviewed?
