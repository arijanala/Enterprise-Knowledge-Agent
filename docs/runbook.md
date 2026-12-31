# Runbook: administrator pages and access checks

This is the day-to-day runbook for the UI pages added for administrators, and for the workflow that
answers the most common support question: *why can this person not retrieve this document?*

Everything here is read-only observation or an explicitly recorded change. There is no console, no
shell and no cross-tenant view: every page and endpoint is scoped to the tenant in the caller's
token, and every change writes an audit event.

## Who sees what

| Page | Route | Who can open it |
| --- | --- | --- |
| Workspace (run list + new run) | `/` | Everyone signed in; the run list is yours, or the whole tenant for administrators |
| Team workspace | `/Team` | Everyone signed in; runs shared with the caller's teams |
| Run timeline | `/Run/{id}` | The run's owner, a member of a team it is shared with, or a tenant administrator |
| Incidents | `/Incidents` | Everyone signed in (resolve is administrator-only) |
| Services | `/Services` | Everyone signed in |
| Approval inbox | `/Approvals` | Administrators |
| Model settings | `/ModelSettings` | Administrators |
| Playbooks (published list + start; admin all versions) | `/Playbooks` | Everyone signed in; management controls only for administrators |
| Playbook editor | `/PlaybookEdit` | Administrators |
| Documents | `/Documents` | Administrators |
| Document detail | `/Document/{id}` | Administrators |
| Access check | `/DocumentAccess/{id}` | Administrators |
| Audit log | `/Audit` | Administrators |
| Session | `/Account` | Everyone signed in |

The **Administration** nav group (Approvals, Documents, Audit) only renders for a caller with the
`administrator` realm role. Opening an administrator page without that role redirects to `/Denied`
rather than showing a blank or partial page, so a missing or misspelled role is visible instead of
looking like an empty tenant.

All pages share three behaviours worth knowing before triaging:

- An expired session signs you out and returns you to `/SignIn`; it never renders a stale page.
- An API error is shown as a banner on the page, with the API's message, instead of a stack trace.
- `404` means the object does not exist **in your tenant** — a document in `tenant-b` looks missing
  to a `tenant-a` administrator, which is the intended answer, not a bug.

## Model settings

Open `/ModelSettings` as an administrator. The page shows the active model, the OpenCode CLI/provider
route, whether the CLI executable is reachable, whether a model is configured, the latest
connection-test status and timestamp, and a notice that hosted models send prompts to the provider
and may have rate limits or changing free availability. Only models in the deployment allow-list
can be chosen; provider credentials stay in the deployment-level OpenCode config/secret and are
never shown. Changing the model applies to new runs only: every run snapshots its model so old
history keeps the model it used. A failure never switches models automatically.

`Test connection` sends one harmless fixed prompt with no user or project data under the configured
timeout and reports success, rate limit, provider unavailable, malformed response or timeout. CLI
reachability is shown separately and does not prove the provider answers. For offline use,
configure a local provider in OpenCode instead of a hosted free model.

Local host mode (`run.ps1 -Local`) sets `OpenCode__Model`/`OpenCode__AllowedModels__0`; the
all-Docker stack maps `OPENCODE_MODEL` and optional `OPENCODE_ALLOWED_MODEL` in
`infrastructure/.env`. Both default to `opencode/big-pickle`. See
[operations](operations.md#model-settings-allow-list-and-provider-credentials).

## Incident playbooks

Administrators manage structured playbooks at `/Playbooks` and `/PlaybookEdit`;
`New starter draft` creates a copy of the `payments-api` starter for review instead of editing the
seeded published version. A playbook defines name, service, goal template (optional `{service}`
placeholder), allowed tools, required evidence sources, approval expectations and post-action
verification steps. It cannot contain scripts, executable expressions, URLs, credentials or provider
configuration.

- **Authoring** — drafts are editable; fields, lengths, tool names, evidence sources and
  verification steps are validated server-side. Only tools from the deployment allow-list can be
  selected; privileged tools always retain `require_approval`.
- **Validation and dry-run** — `Validate` runs deterministic checks for known/allowed tools,
  approval preservation, required evidence, read-only verification and safe content. `Dry-run
  preview` reports resolved tools, forbidden tools, approval requirements and outcome checks with
  `Writes executed: no`; it never calls a tool or the model. Output contains no prompts, secrets or
  incident data. Publishing is blocked for unsafe tools, missing approval or unverifiable success.
- **Publication and versioning** — `Publish` freezes the version; a published playbook cannot be
  edited (`409`). `Create new draft version` copies it to the next draft version. `Retire` stops new
  runs from starting it. Runs keep the exact published version and resolved configuration snapshot
  they started with.
- **Permissions and tenant scope** — only administrators can create, validate, publish, retire or
  view all versions; employees see only published playbooks in their own tenant, and another
  tenant's playbook appears as `404`.
- **Safety boundaries** — a playbook narrows the global tool allow-list and never widens it. A
  privileged write waits for approval and required evidence, and the runner rejects a final answer
  or recovery claim after an action until the configured post-action verification observations
  exist. Server-side four-eyes, exact-call binding, expiry, policy re-checks, execute-once dispatch
  and outcome reconciliation stay in force.

## Incident workflow demo

Use a goal such as:

> "Investigate payments-api 503s: gather incident context, tell me what you cannot confirm, and propose a ticket if impact is confirmed."

What to watch in the run timeline:

1. The agent calls `get_incident_context`. Every section names its source: health (live or catalog,
   with source and freshness), tickets (ticketing when enabled, otherwise local catalog), telemetry,
   deployments and logs. A live health reading shows `degraded`, `healthy`, stale freshness or an
   explicit `unavailable` state. Seeded catalog data stays labelled as catalog and is never shown as
   live.
2. Missing sources are explicit. For example `Telemetry: unavailable; no telemetry signals were
   read.` or `Open incidents: ticketing is unavailable; no ticket data was read.` The agent should
   say it cannot confirm that part instead of calling it healthy or empty.
3. If health and telemetry disagree, the observation keeps both; the answer should explain the
   conflict and not claim the service is healthy.
4. If impact is confirmed, the agent requests `create_incident_ticket`. This is a write, so the run
   moves to `WaitingForApproval` and nothing is created yet. An administrator sees the exact ticket
   arguments, policy environment/rule and the evidence in the approval inbox.
5. Approve creates one ticket (in the configured ticketing system when enabled, otherwise in the
   local tracker). Reject leaves no ticket. A policy change that disables the tool or its rule
   before execution denies the call as `approval_policy_denied` and no ticket is created.

## Optional local Kubernetes demo

This demo is optional. With Kubernetes disabled (the default), the core demo and all tests work
without `kind`, `kubectl` or a cluster. The optional demo uses the disposable `kind` cluster
`knowledge-agent-k8s-demo` and the namespace `knowledge-agent-demo` only.

Setup, inspect, verify and cleanup (from the repository root):

```powershell
./scripts/k8s-demo.ps1 up
# Start the app with the optional overlay reported by up:
docker compose --env-file infrastructure/.env.k8s-demo `
  -f infrastructure/docker-compose.yml `
  -f infrastructure/docker-compose.k8s-demo.yml `
  --profile app up -d --build api worker ui
./scripts/k8s-demo.ps1 verify   # RBAC checks plus opt-in live cluster and sample-health tests
./scripts/k8s-demo.ps1 degrade  # deterministic degraded state for the disposable workload only
./scripts/k8s-demo.ps1 recover  # deterministic healthy state and wait for rollout/readyz
./scripts/k8s-demo.ps1 status
./scripts/k8s-demo.ps1 stop     # stop only the demo cluster container; data kept
./scripts/k8s-demo.ps1 down     # delete only the demo cluster and generated credentials
```

`up` creates the cluster, builds the tiny sample service image from
`infrastructure/kubernetes/sample-service` (Python standard library only, local Docker build, no
registry push), loads it into kind, applies the namespace, least-privilege service account, role,
binding and sample deployment `payments-api`, then writes `infrastructure/.env.k8s-demo` (gitignored)
with an 8-hour token and the cluster CA. The sample container exposes `/healthz` (liveness), `/readyz`
(readiness) and `/status` (version, pod/replica identity, `observedAt` and the simulated state).
`SIMULATED_STATE=healthy|degraded|unavailable` controls the deterministic demo state; the default is
`healthy`. The kind cluster maps container NodePort `30080` to host loopback `http://127.0.0.1:18080`,
so the overlay can read live `/status` and `/readyz` and combine them with the Kubernetes deployment
lookup. `degrade` and `recover` use the operator's `kubectl` to patch only the disposable deployment;
the agent service account is not widened and the controls are not agent tools. The overlay enables
Kubernetes, live sample health and a `scale_deployment` rule limited to `payments-api` in
`knowledge-agent-demo`, with 1 to 4 replicas. Never commit the generated file. Without the overlay,
Compose keeps the usable service catalog and labels it as catalog fallback, never as live.

Demo goal (sign in as `alice`, approve as `admin` in another window):

> The payments-api deployment is degraded under a simulated traffic burst. Check its deployment
> and health with get_recent_deployments. If it has fewer desired replicas than 3, use
> scale_deployment to request 3 replicas for payments-api in the configured namespace. Report what
> the API accepted, and do not claim recovery until the deployment reports all replicas ready and
> the health check passes.

What to verify in the timeline and approval inbox:

1. `get_recent_deployments` shows the deployment, its image and its desired/ready replica counts
   from the demo namespace. No other namespace is readable. `get_service_health` and
   `get_incident_context` show a live sample reading with source (`live sample service
   (/status, /readyz; Kubernetes deployment API)`), freshness (`updated …`), the deployment
   dependency and the simulated `degraded` state. Stale or unreachable readings are labelled stale
   or `unavailable`; seeded catalog data is never presented as live. You can inspect the sample
   endpoint directly at `http://127.0.0.1:18080/status`, `/readyz` or `/healthz`; run
   `./scripts/k8s-demo.ps1 degrade` and `./scripts/k8s-demo.ps1 recover` to exercise deterministic
   degraded and recovered states.
2. `scale_deployment` parks the run in `WaitingForApproval`. The approval card shows the exact
   stored arguments (`service=payments-api`, `replicas=3`), the impact, the matched policy rule and
   the deployment observation. Nothing changes in the cluster yet.
3. Approve as a different administrator. The stored call executes once. The observation says the
   Kubernetes API accepted the scale request and reports the desired replica count (`3`). The
   timeline also records `ActionOutcome`: approved by, executed once, integration result and the
   observation reference. The observation does **not** claim that 3 replicas are ready:
   `./scripts/k8s-demo.ps1 status` or `kubectl -n knowledge-agent-demo get deployment payments-api`
   shows ready replicas, which catch up only after the new pods pass the `/readyz` readiness probe.
   After `./scripts/k8s-demo.ps1 recover`, confirm live health reports `healthy` and the deployment
   reports `3/3 ready` (Available) before claiming recovery. Restore the disposable deployment to 2
   replicas and `healthy` state when done.
4. If the model fails after the action executed, the run stops as `model_unavailable` or
   `model_invalid_response` instead of silently continuing. The `ActionOutcome` step stays visible,
   a terminal guardrail step says the action already executed and was not retried, and the run page
   warns that a privileged action ran before the failure. A repeated model response cannot execute
   the approved action a second time.
5. A request above 4 replicas or for another deployment is denied by policy before any approval or
   API call. Confirm no approval card appears and the deployment is unchanged. Reject, expiry,
   policy change before execution and execute-once behavior are the same as for every other
   privileged tool.

### Uncertain outcome (ambiguous scale) verification

Approval, dispatch and confirmed outcome are different things. Approval is a person's decision to
allow the exact stored call. Dispatch is the point where the worker atomically claims the durable
action intent and sends the write. Confirmed success or known failure is only recorded when the
adapter returns a definitive result. If a timeout or connection loss happens after dispatch, the
outcome is `OutcomeUnknown`; the approval is consumed and no automatic retry occurs. Target-state
reconciliation is a separate, read-only observation after that ambiguity: it records what the
target reports now (for `scale_deployment`, desired and ready replicas separately) and never proves
that the original call succeeded.

To exercise this against the disposable demo only, use the local fixture that applies one scale
call through the operator's kubectl and drops the response:

```powershell
node scripts/k8s-ambiguous-fixture.mjs
./run.ps1 -Local -K8sDemo -SkipBuild -SkipMigration -KubernetesBaseUrl http://127.0.0.1:16444/
./scripts/k8s-demo.ps1 degrade
# Run the scale goal in the browser as alice and approve once as admin.
# Confirm: one PATCH at /fixture/status, run Failed as action_outcome_unknown, UI shows
# Outcome unknown, recorded approval, reconciliation evidence (desired=3, ready distinct),
# the approval was consumed, and no automatic retry.
./scripts/k8s-demo.ps1 recover
kubectl -n knowledge-agent-demo scale deployment/payments-api --replicas=2
./scripts/k8s-demo.ps1 down
```

Reconciliation support: `scale_deployment` reads the deployment after an ambiguous result and
records desired and ready replica counts separately. `create_incident_ticket` passes the stable
action operation ID in the configured idempotency/correlation header only when
`Integrations:Ticketing:IdempotencyHeader` is set and the service supports it; otherwise an ambiguous
ticket create stays `OutcomeUnknown` and is not retried automatically. `restart_service` is
simulated and has no downstream reconciliation. Application-level execute-once cannot guarantee
exactly-once side effects in an external system: an operator must verify the target and start any
new write through a fresh human decision.

Stop the app and return to the default offline configuration by recreating `api` and `worker`
without the overlay (`./run.ps1`). `down` removes only the cluster `knowledge-agent-k8s-demo` and
the generated credentials file; it does not touch Compose volumes or other clusters.

Common issues:

- `kind` or `kubectl` not found: install both and put them on `PATH`; a `kind` binary in
  `data/tools/kind.exe` is also found by the helper.
- Docker engine not running: start Docker Desktop with Linux containers.
- Port `16443` already in use: stop the conflicting service; the demo cluster binds only loopback
  port `16443` and never takes Compose ports.
- Deployment not ready after `up`: the first pull of the kind node image and the
  `python:3.12-alpine` base image for the sample service needs internet; check
  `kubectl -n knowledge-agent-demo get pods` and `kubectl -n knowledge-agent-demo describe pod`.
- `verify` reports a certificate or token error: rerun `./scripts/k8s-demo.ps1 up` to refresh the
  8-hour token and CA data, then recreate `api` and `worker` with the overlay.
- API container cannot reach the cluster or sample health: confirm Docker Desktop resolves
  `host.docker.internal`, that kind maps NodePort `30080` to host loopback `18080`, and that the
  overlay file is passed with `--env-file infrastructure/.env.k8s-demo`. Check
  `http://127.0.0.1:18080/status` and `/readyz` on the host.
- Health shows `unavailable` or stale for `payments-api`: the sample probe reports an explicit
  `unavailable` reading instead of falling back to seeded catalog data. Check the sample status and
  readiness endpoints, the Kubernetes deployment lookup, and `Integrations:Health:StaleAfterSeconds`.
- A run fails as `model_unavailable` or `model_invalid_response`: the model call or output recovery
  is bounded by `Agent:MaxModelCallAttempts` and `Agent:MaxMalformedResponseRetries`, and an already
  executed action is never retried. Check the terminal guardrail and `ActionOutcome` steps to see
  whether a privileged action ran before the failure.
- A run fails as `action_outcome_unknown`: an approved write started, but the downstream response was
  ambiguous. The approval was consumed, no automatic retry occurred, and the action is
  `OutcomeUnknown`. Review the run page's `Outcome unknown` panel and `ActionOutcome` reconciliation
  evidence; verify the target system directly and require a fresh human-approved action before any
  new write. Do not delete or reset the action record to make it retry.

## Approval inbox (`/Approvals`)

The queue of privileged tool calls waiting for a human. Each card carries:

- the tool, the requester, the time, and a **Reversible / Not reversible** badge;
- the goal, and **If approved:** a plain statement of what the call changes;
- **Policy**: the environment, the matched rule (`ApprovalRules[n]` or `default`) and the limits
  that applied, such as maximum replicas, allowed deployments or maximum scale-up delta. If the
  current policy blocks the call, the card shows why and the Approve button is hidden;
- the tools the agent called before asking (`Checked before asking`), as context;
- **Evidence**: the runbook passages and observations the agent relied on;
- **Exact call**: the stored arguments, which are the arguments that execute;
- the expiry time, when a decision after expiry is refused (`Agent:ApprovalExpiryHours`, 72h default).

Decide with **Approve** or **Reject**, optionally with a comment that is recorded on the decision.
The page then forwards to the run timeline so the consequence is visible immediately.

Rules the inbox enforces, from the API:

- **Four eyes**: the requester cannot decide their own approval (409). A lone administrator cannot
  approve their own run's restart; another administrator must.
- **Expiry**: a decision past the window is refused, and the run is failed as `approval_expired`.
- **Executed once**: an approved call is marked executed; asking again is refused.
- **Re-authorization**: the tool policy and approval rules are re-checked when the decision is
  recorded and immediately before execution. A changed policy resets the approval to pending, or
  marks it `Denied` and fails the run as `approval_policy_denied` if the call is no longer allowed.

A card stays actionable until it expires (72 hours by default), so hours of waiting is a decision
backlog, not a fault: the `AgentApprovalPendingForADay` warning says approvers are not responding.
`AgentApprovalExpirySweepStalled` is different — it fires past ~74 hours, when a pending approval
should already have been retired, and means the recovery sweep is not running.

## Documents (`/Documents`)

The corpus for the tenant: upload, filter, replace grants, delete.

**Upload** accepts PDF, DOCX, TXT and Markdown up to the configured size limit, with an optional
department. Upload goes through the same durable ingestion path as the seeded runbooks, so the
document is chunked, embedded and indexed by the worker. Until ingestion reaches `Ready` it exists
but no search can return it.

**Filter** is a server-side `query` over name and department. It does not search document text.

**Replace grants** opens per row and is pre-filled with the document's current grants. It is a
*replacement*, not a merge: what you submit becomes the document's entire ACL. Keep the existing
values in the three fields unless you intend to remove them. A document with no grants is
administrators-only.

**Delete** asks for confirmation, marks the document `deleting`, removes the row (cascading its
grants), removes the stored file best effort and enqueues the vector deletion through the outbox.
Deletion is refused with a conflict while ingestion is in `Processing` (let it finish) and while a
deletion is already in flight. A stored file that cannot be removed is logged as a warning and does
not resurrect the row. Vector removal is asynchronous; a failed vector delete is retried by the
outbox worker, not by the API.

## Document detail (`/Document/{id}`)

The ingestion diagnosis page, reachable from the document name in the corpus table.

| Section | What to read from it |
| --- | --- |
| State badge | `Pending`, `Processing`, `Ready`, `Failed`, `Deleting` |
| Ingestion | attempts, processing start, last update, failure reason |
| File | content type, size, content hash (for duplicates), created time |
| Access | the grants, plus **Check access** and **Manage documents** |

A document is retrievable only in `Ready`. `Failed` shows the failure reason in a red banner; repeat
attempts above 1 mean the worker requeued it until `Ingestion:MaxAttempts` (5 by default). Once that
limit is reached the document stays `Failed` and is not retried automatically; the worker logs a
warning with the document id. A document stuck in `Processing` past the lease (`900` seconds by
default) is a worker problem, not an ACL problem — check the worker's health and ingestion metrics,
not the grants.

## Access check (`/DocumentAccess/{id}`)

The ACL explainer. It evaluates the **same** decision retrieval uses, with the administrator bypass
deliberately switched off, so the answer is what a normal reader gets.

### Workflow

1. **Get the reader's exact claims.** The person can see their own subject id, groups and roles on
   `/Account`. Do not guess: the subject is a Keycloak subject id (a UUID), not a username, and the
   audit log and user grants use that id.
2. **Find the document.** `/Documents` → filter by name → click the name → **Check access**.
3. **Enter the reader.** Subject id is required; groups and roles are comma-separated. They must
   match exactly as the token carries them: a Keycloak group `/engineering` does **not** match a
   grant for `engineering`, and matching is case-sensitive.
4. **Or pick from known principals.** The *Known principals* card lists every principal a grant in
   this tenant names, with the number of documents it appears on, and a case-insensitive filter over
   the id. The buttons fill the form for you: a `user` becomes the subject, a `group` or `role` is
   appended to the matching list, and the other fields are preserved. The list loads the first 100
   principals; filter to narrow it.
5. **Read the verdict.** Allowed or Denied, one sentence of reasoning, and the reader's claims
   echoed back. Then read the ingestion line: a document that is not `Ready` is not retrievable even
   with access, because ACL and state are separate checks.
6. **Read the grants table.** Each grant on the document shows four independent facts — applies to
   this document, grants read, matches the reader, and the resulting **counts**. A grant counts only
   when all three hold.

### Interpreting the verdict

| Verdict / reason | Meaning | Next action |
| --- | --- | --- |
| Allowed — `Granted by group 'engineering'.` | One grant matches; the rest of the table shows why the others do not | Nothing to fix |
| Denied — `The document has no grants, so only administrators can read it.` | Nobody but administrators can read it | Add a grant on `/Documents` |
| Denied — `No grant applies to this document and names this reader's id, groups or roles.` | The grants exist but none match | Compare the reader's values with the grant values character by character |
| Denied — `The document belongs to tenant '…', not '…'.` | You are explaining a document from another tenant | Expected; grants never cross a tenant |
| Allowed but the user still cannot find it | Retrieval is ACL **and** state **and** the query | Check `Ready`, then outbox/index lag, then the user's search terms |
| `404` on the page | No such document in your tenant | Confirm the tenant from `/Account` |

### Common causes, most frequent first

1. **Group name mismatch.** Keycloak groups are often `/engineering`; grants are usually written as
   `engineering`. Fix the grant, or fix the Keycloak group — decide which naming the tenant uses and
   keep it consistent, because matching is exact.
2. **A username where a subject id belongs.** `alice` is not a subject id; the grant will never
   match. Use the value from `/Account`.
3. **The user is not in the group you think.** Groups come from Keycloak, not from this application.
   `/Account` for that user settles it; an administrator can grant the subject id directly as a
   workaround until the group is fixed.
4. **Grants were replaced, not merged.** A later *Replace grants* that omitted a group removed
   access for everyone in it. The audit log shows `document.grants` with the new grant count.
5. **Not ingested yet.** `Allowed` plus a non-`Ready` state means the ACL is fine and the worker is
   the problem.
6. **The picker does not list the user.** The list comes from grants, not from a directory: a person
   who has never been granted anything is absent. Paste their subject id instead.

After a change, re-run the same check with the same claims. If the verdict flips to Allowed and the
document is `Ready`, the reader's identity is no longer the reason for a failed search — look at the
retrieval path (query, embeddings, Qdrant) instead.

## Audit log (`/Audit`)

The tenant's governed actions, newest first: retrieval searches, run starts and cancellations, tool
calls, approval decisions, document uploads and grant changes, incident resolutions, system
recoveries.

- **Show** loads 50, 100 or 200 rows; the default is 100.
- The **filter** is a case-insensitive substring over action, actor (label or subject id), resource
  type, resource id, detail and trace id, applied to the rows already loaded on the page. It does
  not search older rows outside the loaded set (there is no archive feature), so widen `Show`
  before concluding an event is missing.
- `Actor` shows a readable label first: the Keycloak `name` claim when present, otherwise
  `preferred_username`, captured as an optional snapshot when the event was recorded. The stable
  Keycloak subject id remains the authoritative audit and authorization identifier and is shown
  under the label. Historical events with only a subject id show `Unknown user` with a shortened id;
  `system` shows `System`. Names are display only and are never used for authorization or tenant
  filtering.
- `Trace` is the API trace id, the same value in the API's logs — quote it in an escalation.

Actions to look for while triaging:

| Action | Written when |
| --- | --- |
| `agent.run.start` | A run is accepted |
| `agent.run.cancel` | Someone cancels a run |
| `agent.approval.approve` / `.reject` | An administrator decides a request |
| `agent.approval.policy` | A privileged request is allowed or denied by approval policy |
| `agent.approval.expired` | The sweep retires an approval past its window |
| `agent.run.recovered` | The sweep fails a run whose host stopped heart-beating (`run_interrupted`) |
| `document.upload` | A document is accepted for ingestion |
| `document.grants` | A document's grants are replaced (detail carries the count) |
| `document.delete` | A document is deleted |
| `incident.resolve` | An incident ticket is closed |

Entries contain identifiers plus an optional display label — actor subject id, display label,
action, resource, trace — never document text, goals or tool arguments, and retention purges them
after `Retention:AuditDays` (365 by default). The stored subject id stays authoritative for audit
correlation even when a person's display name changes later. The same display rule applies to the
Opened by and Resolved columns on `/Incidents`, the requester and decider on approvals, and the run
starter on `/Run/{id}` and `/Team`.

## Retention, recovery and retries

Use this summary for administrator questions; exact behavior and settings are in
[Operations](operations.md#retention-recovery-and-cleanup).

| Data / process | Default | What happens |
| --- | --- | --- |
| Audit events | 365 days (`Retention:AuditDays`) | Worker deletes rows older than the cutoff; `0` disables. |
| Finished runs | 30 days (`Retention:RunDays`) | Worker deletes runs with `CompletedAt` older than the cutoff; steps and approvals cascade. `0` disables. Runs without `CompletedAt` are never purged. |
| Documents, files and vectors | No automatic retention | Kept until an administrator deletes the document. Delete removes the row and grants, removes the stored file best effort, and queues vector removal through the outbox. |
| Stale running runs | 300 s lease, 30 s sweep | API recovery sweep fails a stale `Running` run as `run_interrupted`, rejects its pending approvals (`Run interrupted.`), audits `agent.run.recovered` and logs a warning. The run is not resumed. |
| Pending approvals | 72 h (`Agent:ApprovalExpiryHours`; `0` disables) | Recovery sweep marks expired approvals `Expired`, fails waiting runs as `approval_expired`, records a guardrail step, audits `agent.approval.expired` and logs a warning. |
| Outbox retries | 10 attempts (`Worker:OutboxMaxAttempts`) | Exponential backoff with jitter while below max attempts; at/after max attempts the message retries every hour forever. No dead-letter queue. |
| Ingestion retries | 5 attempts (`Ingestion:MaxAttempts`), 30 s retry delay, 900 s lease | Stale `Processing` rows are requeued; `Failed` rows retry below the limit. At the limit the document stays `Failed`. Vector cleanup is queued to the outbox and retried there. |

Processed and failed `outbox_messages` rows are not purged by any worker. `RetentionWorker` does not
touch `incident_tickets`, `service_health` or document storage. The worker sweep runs every 60
minutes by default (minimum 5); the first sweep is about one minute after worker startup. If the
worker is down, retention/outbox/ingestion stop; if the API is down, stale-run recovery and approval
expiry stop. Prometheus alerts exist for the recovery sweep and outbox failures, but there is no
max-attempt exhaustion alert or dedicated retention-purge alert.

**Unsupported governance features:** legal holds/retention exceptions, archival/export-before-purge,
scheduled document retention, dead-letter queues and automatic outbox-row cleanup are not implemented.
Age-based purges apply globally and cannot exempt a tenant, document or run. Do not promise these
controls to auditors or operators. Do not test retention by deleting production rows; use the test
suites or a disposable environment.

To inspect stuck work without changing it: check `agent_integration_enabled` and
`agent_integration_calls_total{outcome="failed"}` on `/metrics`, worker logs for
`Integration … failed`, `Outbox message … failed`, `reached max attempts` and `Ingestion failed`,
and (for an operator with database access) `outbox_messages` where `ProcessedAt` is null, including
`Attempts`, `LastError` and `NextAttemptAt`.

## Incidents (`/Incidents`)

The page shows tickets from one source at a time and labels that source clearly:

| Ticketing config | Source badge | Availability badge | What is shown |
| --- | --- | --- | --- |
| `Integrations:Ticketing:Enabled=false` (default) | **Local database** | **Available** | Local `incident_tickets` rows in the tenant, as before. Jira or the webhook is only a mirror; a failed mirror does not remove the local ticket. |
| Enabled and the read succeeds | **External ticketing** | **Available** | External open tickets for the tenant. Local rows are not shown. |
| Enabled and the read fails | **External ticketing** | **Unavailable** | No tickets and a short safe message. The page does not fall back to local rows. |
| Enabled and `status=resolved` or `all` | **External ticketing** | **Open tickets only** | No tickets; a message explains the external source lists open tickets only. |

- Filters: `service` (exact, case-sensitive match for local tickets; passed to the external
  source) and `status` — `open` (default), `resolved`, `all`. The external source supports `open`
  only.
- **Resolve** is local-only and administrator-only. It appears only for open local tickets, asks for
  confirmation, records who resolved it and when, and writes an `incident.resolve` audit event. The
  resolved ticket leaves the open queue; its history is still under `resolved`. External tickets
  have no resolve button, even for an administrator, because no external resolve operation exists.
- **Opened by** and **Resolved** show a readable label (display name, else username) with the stable
  subject id as secondary detail. Tickets created before display snapshots existed show
  `Unknown user` with a shortened id. The stored creator/resolver subject id is unchanged and is
  not used as a name or authorization key.
- The resolve action is not a place to add commentary: the reason belongs in the linked run or the
  tracker.
- An API error (for example the API itself is unreachable) shows the existing error banner instead
  of a misleading empty list.

Manual UI checks (there is no UI test project):

1. Default config: sign in as `alice`, open `/Incidents`. Expect the **Local database** and
   **Available** badges, local tickets, and no Resolve button.
2. Sign in as `admin` with the default config: expect Resolve on open local tickets; resolving
   removes the ticket from `open` and shows it under `resolved`.
3. Enable ticketing against the local test service (or any service implementing `/tickets`): expect
   **External ticketing**, the external tickets, no local tickets, and no Opened by/Resolved columns
   or Resolve button. Choose `resolved` or `all`: expect the **Open tickets only** badge and message.
4. Enable ticketing with the service stopped or returning an error: expect **External ticketing**
   and **Unavailable**, with no tickets and no local rows.
5. Enable ticketing with an empty ticket list: expect **External ticketing**, **Available**, and the
   empty external message.

See `docs/operations.md` for the local HTTP test service commands.

## Services (`/Services`)

The catalog the agent reads with `get_service_health`, so you can see the state it saw: name, status,
summary, last update, and last restart.

A restart timestamp is recorded only when an approved `restart_service` call executes. A run waiting
for approval has restarted nothing, so "Never" alongside a pending approval in the inbox is correct.

When `Integrations:Health` is enabled, live probe results replace the catalog rows; when the probe
cannot answer, the catalog is used instead of leaving the agent blind. A status here can therefore be
seeded demo data — the runbook banner says so, and it is why a status is evidence, not proof.

## Session (`/Account`)

Your own token, as the API reads it: subject, username, name, email, tenant, administrator flag,
groups, roles, token expiry and refresh behaviour, and every remaining claim.

This is the page to have the user open during an access conversation: their subject id and their
exact group and role strings are what the access check needs, and what any grant must match. Wrong
values here are a Keycloak user configuration problem, not an application problem.

## Run list (`/`)

The workspace lists runs 20 at a time, newest first, with **Older runs** and **Newer runs** links that
keep the current filters: yours, or the whole tenant if you are an administrator. The pager states the
page, how many pages the filters match and the filtered total, so a narrowing filter that returns
fewer pages is visible immediately. Reaching back further needs no date filter — page until you find
the run. The **status** and **from/to** date filters are applied by the API, not by the browser, so
they search the tenant's history rather than the visible rows, and they reset paging to the first page. Statuses are `Queued`, `Running`,
`WaitingForApproval`, `Completed`, `Failed`, `Cancelled`.

Use it to answer "what happened overnight" before opening individual timelines, and to find runs
failed with `run_interrupted`, `step_budget_exhausted`, `time_budget_exhausted`, `approval_expired`
or `model_unavailable`.

## Team workspace (`/Team`)

The team workspace lists runs that teammates shared with one of your Keycloak groups, 20 at a time,
newest first, with a status filter. It is read-only: you can read the timeline and watch a run, but
you cannot cancel it or decide approvals.

Open a run you own and use **Team sharing** to pick the teams to share it with (only teams you
belong to appear). Clear every box and save to make the run private again. Each change writes an
`agent.run.share` audit event. A viewer can open the run only while they still belong to a selected
team; sharing never crosses tenants.

Sharing exposes the run's full transcript by design: the goal, answer, tool calls and observations,
including runbook passages and incident context the agent read. Observations are returned as stored
and are not re-filtered against the viewer's document grants, so share only with a team that may
read that material. Both the owner sharing panel on the run page and the Team workspace page state
this; hiding or showing UI controls is not the security boundary because the API authorizes every
read and action.

## API equivalents

Every page is a view over a documented endpoint, so the same workflow works from a script. Authenticate
with an administrator's bearer token:

```bash
API=http://localhost:6224
TOKEN=<administrator access token>

# Which principals can a grant name, in this tenant?
curl -s -H "Authorization: Bearer $TOKEN" "$API/api/admin/principals?q=engineering&take=50"

# Why can this reader not retrieve this document?
curl -s -H "Authorization: Bearer $TOKEN" \
  "$API/api/admin/documents/<document-id>/access?subject=<subject-id>&groups=engineering&roles=employee"

# The document, its state and its grants
curl -s -H "Authorization: Bearer $TOKEN" "$API/api/admin/documents/<document-id>"

# Replace the ACL (replacement, not a merge)
curl -s -X PUT -H "Authorization: Bearer $TOKEN" -H "Content-Type: application/json" \
  -d '{"grants":[{"principalType":"group","principalId":"engineering"}]}' \
  "$API/api/admin/documents/<document-id>/grants"

# Close an incident
curl -s -X POST -H "Authorization: Bearer $TOKEN" \
  "$API/api/admin/incidents/<incident-id>/resolve"
```

The explainer takes at most 50 groups and roles, each up to 256 characters, and a subject id of up to
256 characters. The principal lookup accepts `take` from 1 to 200 (default 50) and a query of up to
128 characters. Invalid input returns a validation problem naming the field, not a 500.

## Limits worth remembering

- The access check explains; it does not authorize. It applies no administrator bypass and never
  widens access.
- Matching is exact and case-sensitive on subject ids, group names and role names.
- The known-principals list is derived from grants, capped at the first 100 in the page, and never
  exposes a principal the corpus does not already mention.
- The audit filter narrows loaded rows; it is not a search of all retained rows or an archive.
- Document grants are replaced wholesale; 100 grants per document at most.
- Delete is refused while a document is processing; deletion is asynchronous through the outbox.
- Every one of these pages and endpoints is tenant-scoped from the token. There is no administrator
  action that reaches another tenant.

## Escalation checklist

When a support case does not resolve on the pages above, collect these before escalating:

1. Tenant id and reader subject id (from `/Account`, from the user themselves).
2. Document id, state, and the verdict text from the access check.
3. The audit `Trace` value for the failing action, plus the action name and timestamp.
4. For retrieval failures with an Allowed verdict: the document's state, the outbox backlog and
   ingestion metrics, and whether the query itself returns anything for a known-good reader.
5. For stuck approvals: the approval's expiry, whether the recovery sweep is running (backlog and
   oldest-pending gauges), and whether the requester is also the only administrator.
6. For failed integrations: the provider's `agent_integration_enabled` value (0 = disabled), any
   `agent_integration_calls_total` failure reason and the matching worker/API warning log. For
   repeated outbox failures: message id, type, attempt count, `LastError` and `NextAttemptAt`; for
   failed ingestion: document id, attempt count against `Ingestion:MaxAttempts` and whether vector
   cleanup is pending.

Related reading: [Operations](operations.md) for the stack and settings,
[Security model](security.md) for how claims, tenants and the ACL boundary are enforced.
