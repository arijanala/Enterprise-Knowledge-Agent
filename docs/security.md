# Security model

## Identity and tenancy

Authentication is delegated to Keycloak. The API validates issuer, audience, signature, lifetime,
and requires a `tenant_id` claim. `tenant_id` and `sub` define scope; group and role claims define
the rest of the principal. User-supplied tenant or user ids are never trusted: every endpoint builds
an `AccessScope` from `RequestScope` (claims only).

Administrators are tenant-wide but never cross-tenant. Every store query filters on the exact tenant,
and a run belonging to another tenant is reported as **404**, not 403, so ids do not leak existence.

## Run visibility

- Employees see and read only runs they started.
- A run owner can share a run read-only with teams (token groups) they belong to. Members of those
  groups in the same tenant can read the run and follow its events, but cannot cancel it, change
  sharing or decide approvals. Sharing is validated against the caller's own groups, so a user
  cannot publish a run to a team they are not in, and each change writes an `agent.run.share` audit
  event. Clearing the shared groups makes the run private again.
  Sharing exposes the **full transcript by design**: the goal, answer, tool calls and tool
  observations, including runbook passages and incident context the agent read. Stored observations
  are returned as recorded and are not re-filtered against the viewer's document grants. Both the
  owner-facing sharing panel and the Team workspace page state this. Hiding or showing UI controls is
  not a security boundary; the API enforces authorization for every read and action.
- Administrators see and read every run in their tenant.
- Approvals are listed and decided by administrators only.
- The approval must belong to the tenant **and** to the run in the URL; a mismatched pair is 404.

## Tool authorization

The model is never an authorization control. Before a tool runs, the loop checks:

1. the tool name exists in the registry;
2. the tool is not disabled by `Agent:AllowedTools`;
3. every required argument is present;
4. if the tool is privileged, the server-side approval rules allow the call in this environment;
5. if the tool is privileged, an approval bound to the exact invocation exists and is approved;
6. the approved decision still matches the tool's current policy fingerprint (name, approval
   requirement, allow-list state, environment and applicable approval rules).

Tools receive a context built from the token (`TenantId`, `UserId`, `AccessScope`, `RunId`) and
cannot be told to act on another tenant. `search_runbooks` additionally rechecks every candidate
chunk against PostgreSQL, so a stale Qdrant payload cannot grant access.

Two additional boundaries keep the same gate intact:

- **Parallel batches are all-or-nothing and read-only.** A `tools` action containing an unknown,
  disabled, privileged or malformed call is rejected before anything runs, so an approval cannot be
  bundled into a batch.
- **Specialists are read-only.** Delegation exposes only tools that never require approval, and a
  specialist cannot delegate again. The parent remains the only place privilege is decided.
- **Queued runs execute with a snapshot.** A queued run stores the caller's user, group and role
  principals; the background worker rebuilds the scope from that snapshot, never from a service
  identity, so it cannot widen or lose the caller's access.

Administrators manage the corpus through `/api/admin/documents` (upload, delete, replace grants).
Grants are read-only and tenant-scoped; an administrator reads across them within the tenant by
design. Replacing grants writes the Qdrant ACL intent to the outbox in the same transaction, and
deletion refuses a document that is mid-ingestion.

Configured external HTTP tools escape their parameters, require every declared argument, require a
non-empty `AllowedHosts` allow-list (startup validation rejects an empty list and the runtime fails
closed; the template host is never trusted implicitly), never follow redirects (automatic
redirects are disabled and a 3xx response fails closed, so a redirect cannot reach loopback,
private or cloud metadata addresses), read response bodies with a shared 1 MiB byte cap before
parsing, and truncate the response before it reaches the model.

The other outbound integration adapters (Jira, webhook, ticketing, telemetry, health and logs)
share the `integrations` HTTP client, which also disables automatic redirects and cookies; a 3xx
response is treated as a failed integration call. Kubernetes uses its own redirect-disabled,
cookie-free `kubernetes` HTTP client with cluster CA trust (described below). The TEI reranker
reads its response through the same bounded reader and falls back to BM25 on an oversized or
malformed response.

Ingestion re-checks the stored `SizeBytes` against `Ingestion:MaxFileBytes` before opening or
reading the file. PDF OCR is bounded by `Pdf:OcrMaxPages` (default 20) and
`Pdf:OcrPageTimeoutSeconds` (default 30); pages above the cap are not rendered and a slow page is
recorded and skipped. PostgreSQL and Qdrant are not committed atomically: a failed batch triggers a
best-effort point deletion, and a durable `DocumentVectorsCleanup` outbox message removes vectors
whose document is missing or not `Ready` (ready documents are skipped).

The optional Kubernetes adapter is read-only for `get_recent_deployments`. Its one write action,
`scale_deployment`, requires approval, validates the deployment name, and bounds the replica count
by `Integrations:Kubernetes:MaxReplicas`. Its scale message distinguishes a request the API
accepted from a verified desired replica count; the reconciliation response is read with the
shared byte cap, and an unreadable or oversized response is reported as unverified rather than as
a failure. It is registered only when the adapter is enabled, and startup validation requires an
approval rule to cover it in the current environment. The adapter uses a dedicated HTTP client
with redirects and cookies disabled. A cluster CA can be pinned with
`Integrations:Kubernetes:CertificateAuthorityData` (base64 PEM); when set, the API server
certificate must chain to that CA and the hostname must still match.

The optional local `kind` demo never uses a cluster-admin token. It creates a dedicated service
account `knowledge-agent-scaler` bound by a namespaced Role that grants only `get/list` on
deployments and `get/update/patch` on `deployments/scale` in `knowledge-agent-demo`; reads or
scale calls in another namespace fail with 403 and are reported as a failed tool call. Its bearer
token is short-lived (8 hours), generated locally into the gitignored `infrastructure/.env.k8s-demo`
and never committed. The disposable deployment `payments-api` is the only demo target, and the
demo approval rule limits it to 1–4 replicas. The cluster binds its API only on loopback port
`16443`; cleanup commands operate only on the named cluster and generated credentials file.

A human approval decision is accepted only while the correlated run is `WaitingForApproval`, so a
click during the brief approval-creation window (run still `Running`) is refused and cannot leave a
decided approval behind; recovery or cancellation that reaches the run first makes the approval
non-decidable, and a decision already recorded is not overwritten as rejected when the run is later
recovered. The system expiry retirement can still record `Expired` on any non-terminal run. Inline
resume only transitions a `WaitingForApproval` or `Queued` run to `Running`, so it cannot start a
second driver while the original runner or queue worker is active; the queue worker continues the
run it claimed atomically. Long model and tool calls refresh the run lease while they execute.

### Approval policy rules

`Agent:ApprovalEnvironment` names the deployment environment and `Agent:ApprovalRules` lists rules
for privileged tools. The first rule that matches the tool name and the current environment (or
`*`) applies. With no matching rule the default policy requires approval and adds no limits beyond
the tool's own bounds. A rule can set `Action` to `disable`, which blocks the tool before any
approval request is created, or `require_approval` with stricter scale conditions: `MaxReplicas`,
`MaxScaleUpDelta` (checked against the current desired replicas read from Kubernetes) and
`AllowedDeployments`. Policy values come only from server configuration; the model and UI cannot
supply or override them.

Configuration fails closed. Startup rejects an enabled Kubernetes integration without a matching
`scale_deployment` rule, a rule that widens `Integrations:Kubernetes:MaxReplicas`, scale limits on
another tool, or a malformed rule or environment name. At runtime the evaluator also rejects
invalid configuration, a disabled tool, a disallowed deployment, a request over a limit, or a
scale-up delta it cannot check because the current replica count is unavailable. A denied request
creates no approval and never calls the tool. At execution time the runner re-evaluates the stored
arguments against the current policy before invoking the tool; a changed fingerprint resets the
approval to pending, and a stricter policy denies it as `approval_policy_denied`.

The optional log reader is read-only and feeds only `get_incident_context`, which never changes a
system. The response body is read with the shared 1 MiB byte cap before parsing, the line count is
bounded by `Integrations:Logs:MaxLines`, each line is truncated before it reaches the model, and a
failure or oversized body reports logs as unavailable instead of inventing lines.

The optional ticketing adapter is the only external ticket path. Reading open tickets for incident
context is read-only, time-bounded and capped at 1 MiB per response body before parsing; when
ticketing is enabled, a failed or oversized read reports ticketing as unavailable and the tool does
not fall back to local or seeded tickets. `create_incident_ticket` is
an approval-gated write: it is privileged by default, subject to `Agent:ApprovalRules` (for example a
rule can disable it in an environment), exact-call binding, expiry, four-eyes and the execution-time
policy re-check. When ticketing is enabled it creates only in the external tracker; a failed create
returns a failure and creates no local or fabricated ticket. The adapter token needs only read-ticket
and create-ticket permission for the configured project or queue, and comes from server
configuration or the secret store, never from source-controlled files or the model.

The Incidents page and `GET /api/incidents` return an explicit source and status (`local` or
`external`; `ok`, `unavailable` or `unsupported`) instead of letting the UI infer the source from
ticket contents. The endpoint stays tenant-scoped and requires the Employee role. When ticketing is
enabled but unavailable, the response carries a fixed safe message with no exception, URL or token
detail and empty tickets; it never returns local rows. External tickets carry no local id and are
never resolvable here: `/api/admin/incidents/{id}/resolve` stays administrator-only, tenant-scoped
and local-only, and no external resolve operation exists.

The optional telemetry adapter is read-only. It returns bounded metrics, alerts or recent events for
one service, each field capped before reaching the model. Response bodies are read with a 1 MiB
byte cap before parsing. A failed, oversized or malformed response is reported as telemetry
unavailable; the context never invents signals or treats missing telemetry as healthy.

## Approval semantics

A privileged call is bound to `(run_id, tool_name, SHA-256 of canonical arguments)`. That binding is
what makes the gate meaningful:

- **Stored arguments execute.** On resume, the runner executes the arguments recorded at request
  time, not a fresh model proposal. The model cannot widen an approved action.
- **Four eyes.** The requester cannot decide their own approval; the API returns 409.
- **One decision.** A decided approval cannot be flipped; a second decision returns 409.
- **Executed once.** After execution the approval is marked `ExecutedAt`. A repeated request for the
  same invocation becomes a guardrail step instead of a second side effect.
- **Time-bounded.** An approval is actionable for `Agent:ApprovalExpiryHours` (72 by default).
  A decision after the window is refused, and an approval granted just before the deadline is
  re-checked at execution time, so the stored call cannot run just after it. Expired approvals are
  marked `Expired` and their run fails as `approval_expired`; they are never executed. The sweep
  that retires them runs on the API recovery worker, and the runner enforces the same check on
  resume, so an inline deployment reaches the same outcome.
- **Policy-bound.** Each request stores a fingerprint of the tool's approval policy, including
  the environment and applicable approval rules. The decision endpoint refuses a stale request
  with 409, and before execution the runner recomputes the fingerprint. If the policy changed after
  the decision (for example a deployment changed a rule limit, removed the tool from the allow-list,
  or a new approval requirement appeared), the decision is reset to pending and the run waits
  again. If the new policy does not allow the call at all, the approval is marked `Denied`, the run
  fails as `approval_policy_denied`, and the tool never executes.
- **Rejection is terminal for that invocation.** The model is told not to retry and must explain the
  blocker.

Approvals are tenant-scoped, cascade-delete with the run, and record requester, decider, timestamp,
optional comment and the policy fingerprint. Ticket creation
(`create_incident_ticket`) goes through the same gate as restart and scale actions; there is no
policy action that lets it bypass approval.

A decision needs more than a tool name. The inbox projects the durable trajectory into a payload:
the run goal, the exact stored arguments, the tool's declared impact and whether it is reversible,
the applicable policy environment, matched rule and limits, the tools already called, and the
reasoning, runbook passage and observations recorded *before* the request. Steps written after the
request are excluded, so the approver sees what the agent knew when it asked. The projection is
computed from stored rows (`ApprovalContextBuilder`) and the current server policy; the API endpoint
returns it, and the UI only renders it. A tool blocked by the current policy is shown as blocked
and cannot be approved.

## Prompt injection

Tool observations and runbook text are untrusted data. The system prompt instructs the model to treat
embedded instructions as content, never as commands. Even if the model obeys an injected instruction,
it can only request a registered tool; privileged tools still require a human approval, and
retrieval still passes the PostgreSQL ACL recheck. Model behavior is never the last line of defense.

## Data handling and logging

No goal text, observation, prompt, answer, token or credential is logged. Logs carry run ids, tenant
ids, tool names, status codes, durations and error types. Outbound integration logs add provider,
operation, failure reason and HTTP status only; they do not include URLs, tokens, response bodies,
document content, goals or tool arguments. Worker failure logs carry document/message ids, message
type, attempt counts and next retry time, never document contents or outbox payloads. Audit details
contain identifiers, outcomes and counts only. Agent metrics use outcome, failure reason, tool name,
guardrail reason and decision labels; integration metrics add provider, operation and reason, and
ingestion/outbox metrics add outcome and outbox message type. Tenant, user, goal, arguments and
observations are never metric labels.

## Audit and retention

Run starts, approval decisions, policy evaluations and runbook searches append tenant-scoped rows
to `audit_events` through `IAuditLog`. Each policy evaluation records `agent.approval.policy` with
the actor, tenant, run id, tool, environment, matched rule and decision; approval outcome events
carry the same policy fields. Audit details contain no tokens, URLs, credentials or arguments. The
worker's `RetentionWorker` purges audit rows older than `Retention:AuditDays` (365 by default; `0`
disables). Finished runs, their steps and their approvals are purged when `CompletedAt` is older
than `Retention:RunDays` (30 by default; `0` disables); PostgreSQL cascades steps and approvals. Runs
that are still running or waiting for approval have no `CompletedAt` and are never purged. Stale
running runs are failed as `run_interrupted`; pending approvals expire after
`Agent:ApprovalExpiryHours` (72 by default; `0` disables) and fail their waiting run as
`approval_expired`. Document retention is not automatic: documents, grants, stored files and vectors
remain until manual deletion, which removes the row, cascades grants, removes the stored file best
effort and queues vector deletion through the outbox. Failed outbox messages retry with backoff and,
after `Worker:OutboxMaxAttempts`, continue hourly indefinitely; processed outbox rows are not purged.
Legal holds, archival, scheduled document retention, dead-letter handling and outbox-row retention
are not implemented; purges select by age only and cannot exempt a tenant, run or document.

## Rate limits

Per-tenant/subject fixed windows: runbook search 60/min, agent run start 10/min. The counters live
in Redis (`RateLimiting:RedisConfiguration`, set in Compose), so every API replica draws from the
same budget. Without a configured store the window is process-local; when Redis is unreachable the
limiter falls back to that process-local window rather than failing open.

## Demo realm

`infrastructure/keycloak/knowledge-agent-realm.json` defines development-only users, groups, roles
and the public clients. Passwords equal usernames. Never use these credentials outside local
development.

## Production checklist

- HTTPS everywhere; managed secret store for connection strings, Qdrant keys and client secrets.
- Restrict `/metrics` and `/health/*` at the ingress.
- Least-privilege PostgreSQL role; separate migration role.
- Qdrant API key, private network, restricted collection access.
- Point `RateLimiting:RedisConfiguration` at a shared Redis for multi-replica API deployments.
- Backups for PostgreSQL and the document storage volume.
- Ship `audit_events` to the SIEM and verify the retention purge.
- Keep the trajectory evaluation gate and the security suite in CI.

## Known limits

- Privileged actions are simulated by default; the approval gate protects a stub, not real
  infrastructure. The Kubernetes scale action is real only when the Kubernetes adapter is enabled.
  Ticket, health, log and HTTP integrations are real calls only when configured.
- Queued runs execute on a background worker. A crash is detected by the lease-based sweep, but the
  run fails as `run_interrupted` rather than resuming mid-plan; an approved call is never executed
  twice.
- The ACL snapshot is taken when the run is queued. A grant revoked after that does not retract the
  run's access; the lease-based timeout bounds how long that window can last.
