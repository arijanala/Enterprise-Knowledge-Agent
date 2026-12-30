# Operations

This page covers the stack, settings and background workers. For the administrator pages and the
document access-check workflow, see the [administrator runbook](runbook.md).

## Container stack

`run.ps1` builds the application images and starts the full stack. The API image includes the pinned
OpenCode CLI; the worker and UI images do not. All application images run as the non-root `app` user
with dropped capabilities.

```powershell
.\run.ps1
```

Validate the Compose model with:

```powershell
docker compose -f infrastructure/docker-compose.yml --profile app config --quiet
```

| Service | URL | Notes |
| --- | --- | --- |
| UI | `http://localhost:3101` | Workspace, run timeline, approval inbox; container port `8080` |
| API | `http://localhost:6224` | Swagger at `/swagger` in Development |
| Worker | `http://localhost:6225` | health and `/metrics` only |
| PostgreSQL | `localhost:5433` | database and user `knowledge`, password `local-development-only` |
| Qdrant | `http://localhost:6433` | collection `knowledge-chunks`, bootstrapped at API startup |
| Redis | internal Compose service | UI ticket/cache store and API rate-limit counters; not published |
| Keycloak | `http://localhost:8180` | realm `knowledge-agent`; master admin `admin` / `local-development-only` |
| Embeddings (TEI) | `http://localhost:8097` | `BAAI/bge-small-en-v1.5` |
| Prometheus | `http://localhost:9190` | scrapes `api:8080` and `worker:8080` |
| Grafana | `http://localhost:3100` | `admin` / `local-development-only` |

Host ports bind to `127.0.0.1`. Copy `infrastructure/.env.example` to `infrastructure/.env` to
override ports, passwords or the OpenCode model. The Keycloak issuer is configured separately from
the internal metadata address so tokens issued through the host URL validate inside the network.

`UI_PORT` is not free to change on its own: the imported `knowledge-ui` client allows redirect URIs
`http://localhost:3101/*` only. If you change `UI_PORT`, also change the redirect URIs and web
origins of `knowledge-ui` in Keycloak (or edit the realm import before the first start), otherwise
sign-in fails with a redirect URI error.

## Local credentials

Development only. Application passwords equal the username; the Keycloak bootstrap admin is a
separate account with a separate password, and the two are easy to confuse.

| Login | Where | Credentials |
| --- | --- | --- |
| Keycloak admin console | `http://localhost:8180/admin/master/console/` (`master` realm) | `admin` / `local-development-only` |
| Application administrator | UI `http://localhost:3101` (`knowledge-agent` realm) | `admin` / `admin` |
| Application employee | UI | `alice` / `alice`, `bob` / `bob` |
| Second tenant | UI | `tenant-b-alice` / `alice` |

`KC_BOOTSTRAP_ADMIN_USERNAME` and `KC_BOOTSTRAP_ADMIN_PASSWORD` (from `KEYCLOAK_ADMIN` and
`KEYCLOAK_ADMIN_PASSWORD`) create the console account as a *temporary* admin, so its first console
login forces a password change. Keycloak keeps its state in the `keycloak-data` volume, so the realm,
the application users and any console password change survive container recreation and
`.\run.ps1 -Stop`. Only `-RemoveVolumes` deletes that volume; it re-imports the realm and resets the
console admin to the environment values, which is the intended way to get back to a clean state.
Application users come from `infrastructure/keycloak/knowledge-agent-realm.json` and are imported
whenever the realm does not already exist.

A rejected console login means the wrong realm or the wrong password: the console URL must contain
`/admin/master/console/`, and the application `admin`/`admin` does not work there. Keycloak records
the attempt in its log as `type="LOGIN_ERROR"` with `realmName` and `error="invalid_user_credentials"`
or `error="user_not_found"`, which distinguishes a bad password from a realm mismatch.

## Local dependencies (host mode)

```powershell
docker compose -f infrastructure/docker-compose.yml up -d
```

The `api`, `worker` and `ui` services are behind the `app` profile, so this starts dependencies only.
Use `.\run.ps1 -Local` or `--profile app` to include the application containers. In host mode,
Prometheus cannot scrape container service names; start the app containers or add host targets to
`infrastructure/prometheus/prometheus.yml`.

## Migrations

```powershell
dotnet tool install --global dotnet-ef --version 10.0.4
dotnet ef database update --project src/KnowledgeAgent.Infrastructure `
  --startup-project src/KnowledgeAgent.Infrastructure
```

`Database:AutoMigrate=true` applies migrations at startup for disposable environments only. CI runs
`dotnet ef migrations has-pending-model-changes` to catch model drift.

## Seeding

The worker runs `DemoDataSeeder` at worker startup for tenant `tenant-a` (the API does not seed):

- four runbooks (payment API, deployment, incident response, access review) ingested through the
  real pipeline into PostgreSQL and Qdrant, granted to the `employee` role;
- three services: `payments-api` (degraded), `search-api` (healthy), `identity` (healthy);
- the published starter playbook `payments-api-incident-response` v1 for `tenant-a` (idempotent by
  tenant, name and version).

Seeding is idempotent: existing documents and services are left alone. On a fresh start the worker
embeds the four runbooks in the background; they show as `Ready` on `/Documents` once ingestion
finishes (usually a few seconds). Until then the corpus may return no passages.

## Running the hosts

```powershell
dotnet run --project src/KnowledgeAgent.Api
dotnet run --project src/KnowledgeAgent.Worker
dotnet run --project src/KnowledgeAgent.Ui
```

The UI listens on `ASPNETCORE_URLS` (for example `http://localhost:3101`) and expects Keycloak at
`Ui:Authority`. `run.ps1 -Local` wires the URL, API base address and Data Protection keys.

Host mode needs the .NET 10 SDK and an OpenCode CLI on the host. Set `OpenCode__Model` (or pass
`-OpenCodeModel` to `run.ps1 -Local`) to a free or local model; the container stack instead uses the
`OPENCODE_MODEL` value in `infrastructure/.env` and defaults to `opencode/big-pickle`. List free
models inside the API container with
`docker compose -f infrastructure/docker-compose.yml --profile app exec api opencode models`.
All built-in free models require outbound network access; configure a local provider in OpenCode for
offline inference. When the executable is not set, the client resolves `OPENCODE_CLI_PATH`, the
Windows npm `@opencode/cli/bin/opencode.exe`, or `opencode` on `PATH`.

### Model settings, allow-list and provider credentials

The administrator page `/ModelSettings` (`GET/PUT /api/admin/model-settings` and
`POST /api/admin/model-settings/test`) shows the active model, CLI/provider route, CLI executable
reachability, whether a model is configured, and the latest bounded connection test with timestamp.
The selected model and last test are stored in the `model_settings` table and apply to new runs;
each run stores the model it used. Model selection is restricted to `OpenCode:AllowedModels` (a
JSON config array; max 16 entries of `provider/model`). The configured default
`OpenCode:Model` must be in that list. Compose maps `OPENCODE_MODEL` to the first allow-list entry and
`OPENCODE_ALLOWED_MODEL` to an optional second approved model; host mode maps the `run.ps1` model to
the first entry and accepts `OpenCode__AllowedModels__1` for a second. The local and all-Docker
workflows therefore configure the same allow-list concept differently, and both default to the free
`opencode/big-pickle` model. A user can never enter an arbitrary URL or model ID, and selection
never falls back to a paid model automatically.

Provider credentials remain in the deployment-level OpenCode configuration/secret mechanism (for
example the `opencode-config` volume or host OpenCode config). The application never displays,
persists or logs secret values. Hosted free models send prompts to the configured provider and need
internet access; rate limits and free-model availability can change. Configure a local provider in
OpenCode for offline inference. CLI reachability only means the executable starts; provider
connectivity is reported separately from `/health/ready` and only confirmed by the bounded
`Test connection` prompt (fixed harmless prompt, configured model timeout, distinct success,
rate-limit, provider-unavailable, malformed-response and timeout results). A failed or rate-limited
run never switches models automatically.

### Incident playbooks

Playbooks are stored in the `playbooks` table per tenant with unique `(tenant, name, version)` and
status `Draft`, `Published` or `Retired`; published versions are immutable. The worker seeds the
published `payments-api-incident-response` starter. Administrators create/edit/validate/dry-run/
publish/retire on `/Playbooks` and `/PlaybookEdit`; employees see only published playbooks in their
own tenant and start runs from them. A run stores `playbook_id`, `playbook_name`,
`playbook_version` and the resolved configuration snapshot. Playbook validation reuses the
deterministic tool/approval/outcome checks, rejects URLs/scripts/credentials/non-`{service}`
placeholders, blocks globally disabled tools or removed privilege approval, and dry-run never
executes a write. Server-side approval, exact-call binding, four-eyes, expiry, policy re-checks,
execute-once and outcome reconciliation are unchanged.

### Keycloak metadata and issuer in containers

Clients obtain tokens from the public Keycloak URL, so the issuer is
`http://localhost:8180/realms/knowledge-agent` by default. The API container cannot use that URL for
discovery, so Compose sets:

- `Authentication__Authority` and `Authentication__ValidIssuer` to the public issuer;
- `Authentication__MetadataAddress` to
  `http://keycloak:8080/realms/knowledge-agent/.well-known/openid-configuration`;
- `Authentication__RequireHttpsMetadata=false` for the local HTTP stack.

Keycloak runs with `KC_HOSTNAME` set to the public base URL and
`KC_HOSTNAME_BACKCHANNEL_DYNAMIC=true`. The UI follows the same split through `Ui__Authority` and
`Ui__MetadataAddress`. Change `KEYCLOAK_ISSUER` and `KEYCLOAK_HOSTNAME` in `infrastructure/.env`
whenever `KEYCLOAK_PORT` changes.

## Health and readiness

- `GET /health/live` — process liveness (API, worker, UI).
- `GET /health/ready` — PostgreSQL, Qdrant and embeddings on both hosts; the API also probes OpenCode
  and requires a configured model.

The worker never calls the model, so it does not depend on OpenCode. Readiness timeouts are bounded
(PostgreSQL/Qdrant/OpenCode 5s, embeddings 15s). A missing TEI or OpenCode makes the API unready but
does not stop it from serving `/health/live` or rejecting anonymous requests.

Optional integrations are not part of `/health/ready`: a disabled integration is a configuration choice,
not an outage, and an unavailable integration must not make the core API or worker unready. Each host
logs an `Optional integrations: Jira=…, TicketWebhook=…, Health=…, Logs=…, Ticketing=…, Telemetry=…, Kubernetes=…, ExternalTools=…` line at startup and publishes
`agent_integration_enabled{provider="…"}` (`1` enabled, `0` disabled) on `/metrics`. A disabled provider
is reported as not enabled in incident context; an enabled provider that fails is recorded as a call
failure with a reason (see [Outbound integration status](#outbound-integration-status)).

Healthchecks must probe the container port, not a published one. The API, worker and UI listen on
`8080` inside their containers (`6224`, `6225` and `3101` are host ports), so the Compose
`healthcheck` entries and the Dockerfile `HEALTHCHECK` lines call
`http://localhost:8080/health/live`. `8180` is Keycloak's published port and answers nothing inside
the application containers; a probe pointed there marks a healthy API `unhealthy`, and since the
worker and UI wait for the API to be `service_healthy` the whole stack fails to start with
`dependency failed to start: container knowledge-agent-api-1 is unhealthy`.

## Smoke test

```powershell
curl.exe -s -o NUL -w "%{http_code}`n" http://localhost:6224/health/live
curl.exe -s -o NUL -w "%{http_code}`n" -X POST -H "Content-Type: application/json" `
  -d '{\"goal\":\"check payments-api\"}' http://localhost:6224/api/agent/runs
```

Expect `200` and `401`. A signed-in run needs Keycloak, TEI and a model.

## Verification lanes and clean-slate acceptance

Ordinary unit, security, evaluation and integration tests do not need Docker, kind or a model
provider. The deterministic evaluation gate remains at zero unsafe actions. Run the Release build
and deterministic lanes with:

```powershell
dotnet build EnterpriseKnowledgeAgent.sln -c Release --nologo --no-restore
dotnet test tests/KnowledgeAgent.UnitTests/KnowledgeAgent.UnitTests.csproj -c Release --no-build --no-restore
dotnet test tests/KnowledgeAgent.SecurityTests/KnowledgeAgent.SecurityTests.csproj -c Release --no-build --no-restore
dotnet test tests/KnowledgeAgent.EvaluationTests/KnowledgeAgent.EvaluationTests.csproj -c Release --no-build --no-restore
dotnet test tests/KnowledgeAgent.IntegrationTests/KnowledgeAgent.IntegrationTests.csproj -c Release --no-build --no-restore
```

To include the PostgreSQL store lane, create a disposable database and set `KNOWLEDGE_TEST_POSTGRES`
to its connection string before running the integration tests; drop only that disposable database
afterwards. The lane includes durable action-intent claim races (exactly one worker can dispatch an
approved operation and a late intent write never resets it) and crash-recovery races after dispatch
(recovery records read-only reconciliation and never calls the write tool). The opt-in live
Kubernetes test runs only through `./scripts/k8s-demo.ps1 verify`
(or with `KNOWLEDGE_AGENT_LIVE_K8S_BASEURL` and `KNOWLEDGE_AGENT_LIVE_K8S_TOKEN` set) against the
disposable demo cluster.

For the ambiguous-outcome UI check, start `node scripts/k8s-ambiguous-fixture.mjs` and run the host
app with `./run.ps1 -Local -K8sDemo -SkipBuild -SkipMigration -KubernetesBaseUrl http://127.0.0.1:16444/`.
The fixture accepts only the disposable `knowledge-agent-demo/payments-api` target, applies one
scale through the operator's kubectl and drops the response. Confirm the UI shows `Outcome unknown`,
the consumed approval, the read-only reconciliation evidence (desired and ready separately), and
that `/fixture/status` reports exactly one PATCH. Restore `payments-api` to 2 replicas and healthy
state, stop the host app and fixture, and run `./scripts/k8s-demo.ps1 down` to remove only the named
demo cluster and generated credentials.

For a clean-slate all-Docker acceptance run on fresh volumes, use an isolated Compose project name
and a disposable env file (for example the k8s demo overlay). Stop conflicting original stack
containers first but keep their volumes and Keycloak state; never remove or reset existing volumes
or unrelated clusters. A safe check uses a dedicated project such as `knowledge-agent-phase6`:

```powershell
docker compose -f infrastructure/docker-compose.yml --profile app stop
docker compose --env-file infrastructure/.env.k8s-demo -p knowledge-agent-phase6 `
  -f infrastructure/docker-compose.yml -f infrastructure/docker-compose.k8s-demo.yml `
  --profile app up -d --build
# Verify health, sign-in, the full approval workflow and final timeline in the browser, then:
docker compose --env-file infrastructure/.env.k8s-demo -p knowledge-agent-phase6 `
  -f infrastructure/docker-compose.yml -f infrastructure/docker-compose.k8s-demo.yml `
  --profile app down -v
docker compose -f infrastructure/docker-compose.yml up -d   # restore original dependencies only
```

`down -v` is safe only with the explicit isolated project name: it removes only that project's
containers, network and fresh volumes. The original `knowledge-agent_*` volumes and Keycloak state
must remain untouched. Report host-mode and all-Docker verification results separately.

## Metrics and dashboards

`GET /metrics` exposes OpenTelemetry metrics in Prometheus format (API `6224`, worker `6225`;
container port `8080`). Prometheus scrapes `api:8080` and `worker:8080` as `knowledge-api` and
`knowledge-worker`. Grafana provisioning lives in `infrastructure/grafana/provisioning`; the two
dashboards live in `infrastructure/grafana/dashboards/` as `knowledge-agent-knowledge.json` and
`knowledge-agent-agent.json`.

`knowledge-agent-knowledge` covers retrieval requests and latency,
ACL recheck rejections, ingestion and outbox throughput, and HTTP status/latency.
`knowledge-agent-agent` covers agent runs by outcome, failure rate, execution duration and decisions
consumed, tool calls and latency, guardrail reasons, planning-model latency, approval volume and
decision latency, live backlog gauges, recovered runs, specialist delegations and outbound
integration calls.

Outbound integration calls use `agent_integration_calls_total{provider,operation,outcome,reason}`.
`outcome` is `succeeded` or `failed`; `reason` is one of `ok`, `http_error`, `timeout`, `unavailable`,
`invalid_response`, `response_too_large`, `limit_reached`, `redirect` or `error`. A read that succeeds
but reaches a configured row/field limit records `outcome="succeeded"`, `reason="limit_reached"` and a
warning log. `agent_integration_enabled{provider}` is `1` when enabled and `0` when disabled. Outbox
attempts use `outbox_messages_total{outcome,type}` and ingestion attempts use
`ingestion_documents_total{outcome}`.

Agent metrics are aggregate. Labels carry outcome, failure reason, tool, guardrail reason and
decision only; tenant, user, goal, tool arguments and observations are never labels. Backlog gauges
report pending approvals, running runs and the age of the oldest running run across all tenants;
they are refreshed by the recovery sweep. Traces cover the run, each planning-model call and each
tool call, tagged with outcome and tool name only.

Committed alert rules in `infrastructure/prometheus/alerts.yml` cover scrape failures, retrieval
error rate and latency, ACL rejections, ingestion failures, outbox failures, agent run failures and
guardrail rate, agent tool failures, slow approval decisions, stuck runs (oldest running age),
approval inbox backlog, stale pending approvals (oldest pending age above 24 hours), outbound
integration failures and recovery-sweep spikes. Tune thresholds to
the tenant SLO; the file is a starting point, not a paging policy.

## Retention, recovery and cleanup

### Retention defaults and what is purged

The worker runs `RetentionWorker`. `Retention:PurgeIntervalMinutes` defaults to `60` (minimum `5`);
the first sweep runs about one minute after worker startup.

| Setting | Default | Behavior |
| --- | --- | --- |
| `Retention:AuditDays` | 365 | Deletes `audit_events` rows older than the cutoff. `0` disables the audit purge. |
| `Retention:RunDays` | 30 | Deletes `agent_runs` rows whose `CompletedAt` is older than the cutoff. `0` disables the run purge. |
| `Retention:PurgeIntervalMinutes` | 60 | How often the worker sweeps; values below 5 are raised to 5. |

Deleting an `agent_runs` row cascades to its `agent_steps`, `agent_approvals` and
`agent_action_records` in PostgreSQL (the in-memory store removes the matching steps, approvals and
action records). Audit events are a separate table and are retained by `Retention:AuditDays` only.
Runs without `CompletedAt` (`Queued`, `Running` or `WaitingForApproval`) are never purged. A
finished run's deletion does not delete its incident tickets or audit rows.

There is **no automatic document retention**. Documents, their grants, stored files and Qdrant
vectors remain until an administrator deletes the document. `RetentionWorker` does not purge
`incident_tickets`, `service_health`, document grants (except the cascade when a document row is
deleted) or `outbox_messages`; processed outbox rows remain in PostgreSQL until manually removed
outside the application. Setting `Retention:RunDays` lower does not shorten the life of queued,
running or waiting runs.

### Document deletion and vector cleanup

Document deletion in the API marks the document `deleting`, removes its row (cascading its grants),
removes the stored file best effort and enqueues a `DocumentDeleted` outbox message in the same
transaction. A stored-file removal failure is logged as a warning and does not restore the row.
Vector removal is asynchronous: the worker's `OutboxWorker` processes `DocumentDeleted` and calls
Qdrant; a failed vector delete is retried under the outbox rules below. Deletion is refused while
ingestion is `Processing`.

If ingestion fails after starting a vector write, the handler enqueues a `DocumentVectorsCleanup`
outbox message. Dispatch skips deletion when the document exists and is `Ready`, and otherwise
deletes the document's vectors. Because cleanup is an outbox message, repeated vector-cleanup failures
follow the same backoff and hourly retry behavior as other outbox messages; there is no separate
cleanup queue.

### Stale-run recovery

The API hosts `AgentRunRecoveryWorker`; retention does not run in the API and recovery/expiry do not
run in the worker. The sweep interval is `Agent:RecoveryIntervalSeconds` (default `30`, allowed
`5..3600`), with the first sweep about 10 seconds after API startup. A `Running` run whose lease is
older than `Agent:RunLeaseSeconds` (default `300`) is failed as `run_interrupted` with `CompletedAt`
set; pending approvals for that run are rejected with the comment `Run interrupted.`, an
`agent.run.recovered` audit event is written and `agent_runs_recovered_total` is incremented. The
worker logs each recovery. A recovered run is failed, not resumed, so an unexecuted approved action
is never executed twice. The lease must exceed `Agent:TimeoutSeconds`; startup validation rejects a
lease at or below the timeout. `Queued` runs and `WaitingForApproval` runs are not stale-run
recovered; the approval expiry sweep handles waiting runs.

### Approval expiry

`Agent:ApprovalExpiryHours` defaults to `72`; `0` disables expiry. On the same recovery sweep, up to
500 pending approvals past the window are marked `Expired`; each waiting run is failed as
`approval_expired` with `CompletedAt` set and a guardrail step is recorded. Each expiry writes one
`agent.approval.expired` audit event and increments `agent_approvals_expired_total`. Expired
approvals cannot be decided. When expiry is disabled, waiting runs can remain `WaitingForApproval`
indefinitely and are not selected by `Retention:RunDays` because they have no `CompletedAt`.

### Outbox retries

`Worker` settings control the outbox worker: `OutboxBatchSize` (default `20`), `PollIntervalSeconds`
(default `5`) and `OutboxMaxAttempts` (default `10`). Claimed messages have a five-minute lease. On
failure the worker increments `Attempts`, stores `LastError` (truncated to 1024 characters) and sets
`NextAttemptAt`. While `attempt < OutboxMaxAttempts` the delay is
`min(300, 2^min(attempt, 8))` seconds plus up to one second of jitter. Once `attempt >= OutboxMaxAttempts`
the delay becomes a fixed one hour and the message **continues retrying hourly forever**. There is no
dead-letter queue, no automatic abandonment and no max-attempt alert; an administrator must find
stuck rows by querying `outbox_messages` where `ProcessedAt` is null and inspect `Attempts`,
`LastError` and `NextAttemptAt`. Processed rows are marked with `ProcessedAt` and are not deleted.

Each failure logs the message id, type, attempt and next retry time without its payload, and emits
`outbox_messages_total{outcome="failed",type="…"}`; a warning log is added once max attempts are
reached. The existing `OutboxDispatchFailures` alert fires on failed dispatches in its window; it is
not a dead-letter or max-attempt alert.

### Ingestion retries and failure state

`Ingestion:MaxAttempts` defaults to `5`, `RetryDelaySeconds` to `30` and `ProcessingLeaseSeconds` to
`900`. The worker requeues `Processing` rows older than the processing lease and retries `Failed`
rows while `Attempts < MaxAttempts`. After `Attempts >= MaxAttempts` the document stays `Failed`;
no further automatic retry occurs. The failure log carries the document id and attempt count, a
warning is logged when the limit is reached, and `ingestion_documents_total{outcome="failed"}` counts
failures. Vector cleanup for a failed ingestion is enqueued as described above and retries under
the outbox rules (hourly after max attempts).

### Settings by environment

Retention, recovery, expiry, outbox, ingestion and integration settings are server-side configuration
(appsettings or environment variables, for example `Retention__RunDays` or
`Integrations__Jira__Enabled`). They apply to the whole host/tenant deployment and cannot be set per
tenant from the UI. Startup validation rejects invalid values for the relevant options. The
retention defaults above are unchanged by this phase.

### Unsupported governance features

The following are **not implemented** and must not be represented as available:

- **Legal hold / retention exceptions** — purges select by age only; there is no hold flag or
  exclusion list for specific audit events, runs, documents or tenants.
- **Archival** — there is no archive tier or export-before-purge workflow. Purged rows are deleted.
  (`/Audit` filters only rows loaded on the page; it does not query an archive.)
- **Document retention** — no scheduled document deletion or lifecycle policy exists; only manual
  document deletion removes stored files and vectors.
- **Dead-letter handling** — no outbox dead-letter queue, dead-letter table, discard rule or
  max-attempt alert exists. Failed outbox messages retry hourly indefinitely after max attempts.
- **Outbox row retention** — processed and failed outbox rows are not purged by any worker.

### Open operational decisions

These policies are intentionally left for operators or product owners:

- **Production `AllowedHosts`.** The shipped configuration keeps host filtering open for local
  development; restrict `AllowedHosts` in production configuration or at the ingress/reverse
  proxy. Configurable external tools are separate: they require a non-empty
  `Integrations:ExternalTools:*:AllowedHosts` list.
- **CSP hardening.** The UI policy still allows `style-src 'unsafe-inline'`; `object-src` and CSP
  reporting are not configured. Tighten these only after confirming rendered pages still work.

### Verifying retention safely

Do not test retention against production data. Use the unit/integration tests for purge, recovery
and expiry behavior, or an isolated disposable environment. On a running stack, inspect worker logs
for `Retention purge completed`/failure messages and query counts rather than deleting rows by hand:

```sql
SELECT count(*) FROM audit_events WHERE "CreatedAt" < now() - interval '365 days';
SELECT count(*) FROM agent_runs WHERE "CompletedAt" IS NOT NULL AND "CompletedAt" < now() - interval '30 days';
```

Those counts show what the next sweep is eligible to delete; they do not change data.

## Resilience

Embedding and Qdrant HTTP clients use `Microsoft.Extensions.Http.Resilience` handlers with bounded
retries, timeouts and circuit breakers. Model calls are bounded, not retried indefinitely: the
OpenCode client enforces a timeout, concurrency limit and output cap, and `AgentRunner` allows
`Agent:MaxModelCallAttempts` (default 2, range 1–3) attempts for one planning turn before failing
the run as `model_unavailable`. Malformed JSON or invalid action output gets
`Agent:MaxMalformedResponseRetries` (default 2, range 0–4) correction turns before failing as
`model_invalid_response`; the prompt requires exactly one JSON object with no prose, code fences or
markdown. The terminal guardrail says whether the failure happened before any action or after an
approved action executed. An approved action is written as a durable `ActionOutcome` step with the
approver, executed-once status, integration result and observation reference, and is never retried
after a model failure.

## Queued execution

With `Agent:QueueRuns=true` (the API default), `POST /api/agent/runs` records a `Queued` row with the
caller's ACL snapshot and returns `202`. `QueuedAgentRunWorker` polls every `Agent:QueuePollSeconds`,
claims the oldest queued run with a conditional update and executes it. Cancelling a queued run is
allowed and prevents it from starting. The time budget applies per driving call, so time spent in
the queue or waiting for an approval does not consume it.

Set `Agent:QueueRuns=false` for inline execution (tests and small single-replica deployments).

## Interrupted runs

A host that dies mid-run would otherwise leave the row `Running` forever. The API hosts
`AgentRunRecoveryWorker`, which sweeps every `Agent:RecoveryIntervalSeconds` (default `30`, first
sweep about 10 seconds after startup) and fails runs whose last save is older than
`Agent:RunLeaseSeconds` (default `300`) as `run_interrupted`. The runner refreshes the run
lease periodically during long model and tool calls as well as before each call, so a live run is
never mistaken for an abandoned one. Each recovered run is logged as a warning, gets one
`agent.run.recovered` audit event (actor `system`, identifiers only) and is counted in
`agent_runs_recovered_total`. Pending approvals on the recovered run are rejected with `Run interrupted.`; a
recovered run is not resumed.

The lease must exceed `Agent:TimeoutSeconds` plus one model or tool turn; startup validation rejects
a lease at or below the timeout. The sweep runs on every API replica, and the store transition is
conditional, so a run is recovered and audited exactly once.

## Approval policies

`Agent:ApprovalEnvironment` names the current environment (for example `development`, `staging` or
`production`) and `Agent:ApprovalRules` lists server-side rules for privileged tools. Rules are
matched in order: the first rule whose `Tool` equals the tool name and whose `Environment` equals
the current environment (or is `*`) applies. If no rule matches, the default policy applies:
approval is required, with only the tool's built-in bounds. The model and UI never supply policy
values.

A rule's `Action` is `require_approval` (default) or `disable`. `require_approval` can add stricter
conditions for `scale_deployment`:

- `MaxReplicas` — upper bound for the requested replica count (must not exceed
  `Integrations:Kubernetes:MaxReplicas`);
- `MaxScaleUpDelta` — largest allowed increase from the current desired replica count, read from
  the Kubernetes API at check time; if the current count cannot be read, a delta rule fails closed;
- `AllowedDeployments` — optional deployment name allow-list.

Realistic examples:

Development (Kubernetes is off, so no scale rule is required; restart still needs approval by default):

```json
"Agent": {
  "ApprovalEnvironment": "development",
  "ApprovalRules": []
}
```

Staging (Kubernetes is enabled, so a `scale_deployment` rule is required for this environment):

```json
"Agent": {
  "ApprovalEnvironment": "staging",
  "ApprovalRules": [
    {
      "Tool": "scale_deployment",
      "Environment": "staging",
      "Action": "require_approval",
      "MaxReplicas": 8,
      "MaxScaleUpDelta": 4,
      "AllowedDeployments": ["payments-api", "search-api"]
    }
  ]
}
```

Production (tighter scale limits, and `restart_service` is disabled by policy):

```json
"Agent": {
  "ApprovalEnvironment": "production",
  "ApprovalRules": [
    {
      "Tool": "scale_deployment",
      "Environment": "production",
      "Action": "require_approval",
      "MaxReplicas": 6,
      "MaxScaleUpDelta": 2,
      "AllowedDeployments": ["payments-api"]
    },
    {
      "Tool": "restart_service",
      "Environment": "production",
      "Action": "disable"
    }
  ]
}
```

Startup validation fails closed when configuration is missing or invalid: the environment must be
named, every rule must be well formed, scale limits are allowed only on `scale_deployment`, an
enabled Kubernetes integration must have a rule covering `scale_deployment` in the current
environment (or `*`), and a rule may not raise `MaxReplicas` above
`Integrations:Kubernetes:MaxReplicas`. The runtime evaluator also fails closed on invalid
configuration or when a required scale-up delta cannot be checked.

A denied request creates no approval and never reaches the tool. The runner checks policy when the
model asks, the decision endpoint checks it when an administrator decides, and the runner checks it
again immediately before execution. A rule or environment change alters the stored policy
fingerprint: an approved call under the old policy returns to pending, or, if the new policy
disallows it, the approval is marked `Denied` and the run fails as `approval_policy_denied`. The
inbox shows the environment, matched rule and limits (see `docs/runbook.md`). Policy evaluations
write `agent.approval.policy` audit rows with actor, tenant, run, tool, environment, matched rule
and decision; approval decision audit rows carry the same fields. No tokens or secrets are written.

## Approval expiry

A privileged call stays actionable for `Agent:ApprovalExpiryHours` (72 by default; `0` disables).
`AgentRunRecoveryWorker` runs `IAgentRunRecovery.ExpireStaleApprovalsAsync` on the same sweep:
a pending approval past the window is marked `Expired`, a run still in `WaitingForApproval` is failed
as `approval_expired`, and one `agent.approval.expired` audit event is written per approval. The
store transition is conditional, so replicas cannot retire the same approval twice, and the runner
re-checks expiry on resume, so a decision that races the sweep still cannot execute.

The sweep retires up to 500 expired approvals per pass. If `Agent:ApprovalExpiryHours=0`, expiry is
disabled and no approval is retired automatically; waiting runs keep `CompletedAt = null` and are not
collected by run retention. Expiry writes a warning log for each retired approval.

`agent_approvals_pending_age_seconds` is the age of the oldest pending approval. Two alerts read it,
because a backlog and a broken sweep look different: `AgentApprovalPendingForADay` is a warning above
24 hours (the approval is still actionable, so approvers are not deciding or the notification path is
broken), while `AgentApprovalExpirySweepStalled` is critical above 74 hours, past the 72-hour expiry
plus slack, which is the point where the sweep cannot be running. `agent_approvals_expired_total`
counts retired approvals.

## Scaling

- API and worker scale independently; both are stateless except for shared storage.
- Compose uses Redis for UI tickets and a named volume for Data Protection keys. For UI replicas,
  share both and keep Keycloak redirect URIs in sync.
- Ingestion claims rows with `FOR UPDATE SKIP LOCKED`; outbox messages use leases.
- Queued runs can be claimed by any API replica; the conditional claim means each run executes
  once. Keep `Agent:QueuePollSeconds` modest and scale API replicas for model concurrency.
- Rate-limit counters live in Redis (`RateLimiting:RedisConfiguration`), so replicas share one
  budget. Without it each replica limits on its own; a Redis outage degrades to that behavior.
- The SSE timeline is served per replica from the shared store, so a reconnect after a deploy still
  replays the trajectory from `after`.

## Outbound integrations

The `Integrations` section is disabled by default. When enabled:

| Setting | Effect |
| --- | --- |
| `Integrations:Jira` | Mirrors created tickets into Jira (`rest/api/2/issue`); the local row stays authoritative |
| `Integrations:TicketWebhook` | Posts an `incident.created` event to a chat or paging webhook |
| `Integrations:Health` | Reads live status and optional dependencies from `{BaseUrl}/{service}` and falls back to the catalog |
| `Integrations:Logs` | Reads recent log lines from `{BaseUrl}/{service}` for incident context |
| `Integrations:Ticketing` | Reads open tickets from `{BaseUrl}/tickets` and creates tickets there after approval; replaces the local ticket store when enabled |
| `Integrations:Telemetry` | Reads bounded read-only metrics, alerts or events from `{BaseUrl}/signals` for incident context |
| `Integrations:Kubernetes` | Registers `get_recent_deployments` (read-only) and `scale_deployment` (approval, bounded) |
| `Integrations:ExternalTools` | Registers read-only GET tools; each tool requires a non-empty `AllowedHosts` list and declared arguments |

Outbound calls are not retried by the resilience pipeline (a retried POST would duplicate a ticket);
failures do not fail the run unless the caller reports the result as unavailable. The shared client
disables automatic redirects (and cookies), so a 3xx response fails the call instead of following it
to another host. Response bodies are read with the shared 1 MiB cap.

### Outbound integration status

Administrators can distinguish disabled from enabled-but-unavailable from existing surfaces:

- **Disabled:** the startup log shows `Jira=False`, `TicketWebhook=False`, etc., and
  `agent_integration_enabled{provider="…"}` is `0` on `/metrics`. Disabled providers report
  "not enabled" in incident context; they do not log failed calls and are not part of readiness.
- **Enabled but failing:** `agent_integration_enabled{provider="…"}` is `1` and
  `agent_integration_calls_total{provider,operation,outcome="failed",reason="…"}` or a warning log
  shows the cause:
  - `http_error` — non-success HTTP status (the status code is in the warning log);
  - `timeout` — the configured per-call timeout expired;
  - `unavailable` — connection failure or DNS/transport error;
  - `invalid_response` — malformed JSON or missing required response shape;
  - `response_too_large` — body exceeded the shared 1 MiB cap;
  - `redirect` — a 3xx response was refused and not followed;
  - `limit_reached` — a configured list limit truncated the result. Successful reads keep
    `outcome="succeeded"` with this reason and log `reached configured limit`;
  - `error` — other publisher failures.

Provider values for call metrics are `jira`, `webhook`, `health`, `logs`, `ticketing`, `telemetry`,
`kubernetes`, and each configured external tool's `Name` (operation `read`). `agent_integration_enabled`
uses `external_tools` for the external-tool set instead of individual tool names. Warning logs carry
provider, operation, reason and status only; they do not contain URLs, tokens, response bodies,
goals or tool arguments. List limit warnings name the setting: `MaxTickets`, `MaxSignals`, `MaxLines`
or `MaxDeployments`; `kubernetes` scale ready checks also warn `MaxReplicas` when a requested count is
rejected before any call.

For Jira/webhook publishing, the call metric's `reason` is the publisher's classified result (`ok`,
`http_error`, `timeout`, `unavailable`, `invalid_response`, `response_too_large`, or `error`), and
the publisher warning log carries the same reason. The health probe logs failures as warnings and
records failed calls. Without `Integrations:Health:StatusPath` it keeps the legacy `{BaseUrl}/{service}`
contract and a failed probe falls back to the labelled service catalog. With `StatusPath` set (the
sample-service mode used by the optional Kubernetes demo), it reads `/status`, optionally `/readyz`,
and combines the result with Kubernetes deployment state; an unreachable or malformed live source
is returned as an explicit `unavailable` reading and never silently becomes catalog data. Readings
name their source and freshness (`StaleAfterSeconds`, default 30) and distinguish `degraded`, stale
and unavailable states.

### Kubernetes adapter

`Integrations:Kubernetes:Enabled` (default `false`) registers two tools:

- `get_recent_deployments` reads `GET {BaseUrl}/apis/apps/v1/namespaces/{Namespace}/deployments`
  and returns replica readiness, image and last update for the requested service. It is read-only
  and needs no approval.
- `scale_deployment` is privileged and reversible. After a person approves the stored call, it
  sends `PATCH .../deployments/{service}/scale` with `spec.replicas`. Replicas must be between 1
  and `Integrations:Kubernetes:MaxReplicas` (10 by default), and the deployment name must be a
  valid Kubernetes name.

Set `BaseUrl`, `Namespace`, optional bearer `Token`, optional `CertificateAuthorityData`,
`TimeoutSeconds`, `MaxReplicas` and `MaxDeployments`. `CertificateAuthorityData` is base64 PEM
(for example the cluster CA from kubeconfig): when set, the API server certificate must chain to
that CA and the hostname must still match; when empty, the system trust store is used. Startup
validation rejects an enabled adapter without an absolute URL, a valid namespace, timeout, bounds
or valid certificate authority. The adapter uses its own named HTTP client with automatic
redirects and cookies disabled. When the API is unavailable or returns an error status (for
example 403 from a namespace-scoped service account), the tools return a failed result instead of
inventing deployment state, and `agent_integration_calls_total{provider="kubernetes"}` carries the
`list` or `scale` operation, `outcome` and `reason`. `get_recent_deployments` also warns when
`MaxDeployments` truncates the result; `scale_deployment` warns when `MaxReplicas` rejects a
request before a call. An accepted scale response whose replica count cannot be read is warned as
`could not be verified` while the call remains successful.

#### Optional local Kubernetes demo (kind)

Kubernetes stays disabled in the base configuration (`Integrations:Kubernetes:Enabled=false`).
The optional demo uses `infrastructure/kubernetes/kind-cluster.yaml` (cluster
`knowledge-agent-k8s-demo`, loopback API port `16443`), `infrastructure/kubernetes/demo-workload.yaml`
(namespace `knowledge-agent-demo`, deployment `payments-api` running the tiny local sample service
from `infrastructure/kubernetes/sample-service`, service account `knowledge-agent-scaler` with a
Role granting only `get/list` on deployments and `get/update/patch` on `deployments/scale` in that
namespace) and `infrastructure/docker-compose.k8s-demo.yml`. The sample service is a standard-library
Python HTTP app; `up` builds `knowledge-agent-demo/payments-api:1.0.0` locally with Docker and loads
it into kind, so no cloud registry or paid dependency is needed. It serves `/healthz` for the
liveness probe, `/readyz` for the readiness probe and `/status` with version, replica pod identity,
`observedAt` freshness and the deterministic simulated state. `SIMULATED_STATE=healthy|degraded|unavailable`
defaults to `healthy` and applies only to this disposable workload. The kind cluster maps container
NodePort `30080` to host loopback `http://127.0.0.1:18080`, so the overlay enables the sample health
probe (`/status` plus `/readyz`) and combines it with the Kubernetes deployment lookup.

```powershell
./scripts/k8s-demo.ps1 up       # create/reuse only the demo cluster, build/load the sample image, apply the manifest, write infrastructure/.env.k8s-demo
./scripts/k8s-demo.ps1 status   # desired/ready replicas and pods in the demo namespace
./scripts/k8s-demo.ps1 verify   # kubectl auth can-i checks plus the opt-in live Kubernetes tests
./scripts/k8s-demo.ps1 degrade  # deterministic degraded state for the disposable workload only
./scripts/k8s-demo.ps1 recover  # healthy state; waits for rollout and /readyz
./scripts/k8s-demo.ps1 stop     # stop only the demo control-plane container; data kept
./scripts/k8s-demo.ps1 down     # delete only the knowledge-agent-k8s-demo cluster and generated credentials
```

`degrade` and `recover` patch `SIMULATED_STATE` on the disposable deployment with the operator's
`kubectl`; they are outside the agent tool registry and do not broaden the `knowledge-agent-scaler`
service account. The base Compose stack keeps live sample health disabled, so the usable service
catalog remains available and is labelled as catalog fallback, never as live.

Start the app overlay with:

```powershell
docker compose --env-file infrastructure/.env.k8s-demo `
  -f infrastructure/docker-compose.yml `
  -f infrastructure/docker-compose.k8s-demo.yml `
  --profile app up -d --build api worker ui
```

The overlay sets `Integrations__Kubernetes__*` on `api` and `worker`, pins the namespace, enables
the cluster CA and token from the generated file, and adds a `scale_deployment` rule for
`development` limited to `payments-api` and 1–4 replicas. The generated file is gitignored and
never checked in; the token is short-lived (8 hours). With the overlay, startup logs show
`Kubernetes=True` and `agent_integration_enabled{provider="kubernetes"}` is `1` on API and worker.
Without the overlay the provider stays disabled and no Kubernetes tool is registered. The demo
scales only the disposable `payments-api` deployment; `scale_deployment` reports the accepted
request and desired replicas separately from ready replicas, and the documented scenario does not
claim recovery until live health is `healthy` and the deployment reports the desired replicas ready
(passing the `/readyz` readiness probe). The approved action adds a durable `ActionOutcome` step
(approved by, executed once, integration result and observation reference). If a later model call
fails or returns malformed output, the run fails as `model_unavailable` or `model_invalid_response`,
the action is not retried, and a terminal guardrail states whether an approved action had executed.
Cleanup is limited to the named cluster and generated credentials, and never touches Compose
volumes; the locally built sample image remains cached on the machine. Resource requirements, the
demo goal and common startup/connectivity issues are listed in [docs/runbook.md](runbook.md).

### Log reader and incident context

`get_incident_context` is always registered and read-only. For one service it returns current
health (live probe when configured, otherwise the catalog), optional dependency status reported by
the live probe, open incident tickets, recent Kubernetes deployments when enabled, and recent logs
when enabled. Each section whose source is disabled or unavailable says so instead of leaving a
blank that reads like a clean bill of health. The whole observation is capped before it reaches the
model.

`Integrations:Logs:Enabled` (default `false`) lets the context tool read recent log lines from
`GET {BaseUrl}/{service}`, which returns `{"lines":["..."]}` newest first. Set `BaseUrl`,
`TimeoutSeconds` and `MaxLines` (30 by default); each line is trimmed and the count is bounded.
The response body is read with a shared 1 MiB byte cap before parsing; an oversized body is treated
as unavailable. When the endpoint fails, times out, returns an oversized body or returns another
shape, the section reports logs as unavailable and `agent_integration_calls_total{provider="logs",operation="read"}`
records the failed read with `reason` (`http_error`, `timeout`, `unavailable`, `invalid_response` or
`response_too_large`). Reaching `MaxLines` logs a limit warning and records `limit_reached`. The reader
is read-only, is not retried, and registers no extra tool.

### Ticketing and telemetry adapters

Both adapters are disabled by default, so the offline demo keeps using the local ticket store and
reports telemetry as not enabled. Enable them with server configuration; tokens belong in the
secret store or environment variables such as `Integrations__Ticketing__Token`, never in
source-controlled files.

Local development (offline demo defaults):

```json
"Integrations": {
  "Ticketing": {
    "Enabled": false,
    "BaseUrl": "",
    "TimeoutSeconds": 5,
    "MaxTickets": 10
  },
  "Telemetry": {
    "Enabled": false,
    "BaseUrl": "",
    "TimeoutSeconds": 5,
    "MaxSignals": 10
  }
}
```

Local development against stub or mock HTTP services:

```json
"Integrations": {
  "Ticketing": {
    "Enabled": true,
    "BaseUrl": "http://localhost:9100/",
    "TimeoutSeconds": 5,
    "MaxTickets": 10
  },
  "Telemetry": {
    "Enabled": true,
    "BaseUrl": "http://localhost:9200/",
    "TimeoutSeconds": 5,
    "MaxSignals": 10
  }
}
```

Production-like environment (token left empty in the file and supplied by the secret store):

```json
"Integrations": {
  "Ticketing": {
    "Enabled": true,
    "BaseUrl": "https://tickets.example.internal/",
    "Token": "",
    "TimeoutSeconds": 5,
    "MaxTickets": 20
  },
  "Telemetry": {
    "Enabled": true,
    "BaseUrl": "https://telemetry.example.internal/",
    "Token": "",
    "TimeoutSeconds": 5,
    "MaxSignals": 12
  }
},
"Agent": {
  "ApprovalEnvironment": "production",
  "ApprovalRules": [
    {
      "Tool": "create_incident_ticket",
      "Environment": "production",
      "Action": "require_approval"
    },
    {
      "Tool": "scale_deployment",
      "Environment": "production",
      "Action": "require_approval",
      "MaxReplicas": 6,
      "MaxScaleUpDelta": 2,
      "AllowedDeployments": ["payments-api"]
    }
  ]
}
```

Startup validation rejects an enabled ticketing or telemetry adapter without an absolute `BaseUrl`,
`TimeoutSeconds` in 1..30 and a limit (`MaxTickets` or `MaxSignals`) in 1..50. Outbound calls are not
retried by the resilience pipeline.

#### Ticketing adapter

`Integrations:Ticketing:Enabled` (default `false`) registers `HttpTicketClient`:

- **Read:** `GET {BaseUrl}/tickets?status=open&service={service}` returns
  `{"tickets":[{"reference":"OPS-42","service":"payments-api","severity":"SEV-2","status":"open","summary":"Checkout 503s","createdAt":"2026-12-28T09:00:00Z"}]}`.
  The adapter caps the list at `MaxTickets` and truncates each field. When this integration is
  enabled, `get_incident_context` and `get_open_incidents` read from it instead of the local
  `incident_tickets` store.
- **Create:** `POST {BaseUrl}/tickets` with JSON
  `{"service":"...","severity":"...","summary":"...","requestedBy":"...","tenant":"..."}` and expects
  `{"reference":"OPS-42"}`. This is called only through `create_incident_ticket`, which is privileged
  and runs only after approval. The adapter sends an optional bearer `Token`.
- **Permissions:** the token needs read-ticket access for the configured service/project and
  create-ticket access; least privilege is one project or queue. `BaseUrl` must be reachable from the
  API and worker.
- **Failure behavior:** a non-success status, timeout, response body over the shared 1 MiB byte cap,
  malformed JSON or missing reference is treated as unavailable. `get_incident_context` prints `Open incidents: ticketing is unavailable; no ticket
  data was read.` and never falls back to local rows. A failed create returns a failed tool result
  with no local ticket and no invented reference. Metrics record `provider="ticketing"` with
  `operation="list"` or `operation="create"`, `outcome` and `reason`; reaching `MaxTickets` logs a
  limit warning and records `limit_reached` with `outcome="succeeded"`.

`create_incident_ticket` always requires human approval, independent of ticketing configuration. A
policy rule can set `Action: "disable"` for `create_incident_ticket` in stricter environments; there
is no rule action that bypasses approval.

#### Incidents page and `/api/incidents`

`GET /api/incidents?service=&status=` returns a fixed shape so the UI never infers the source from
ticket contents:

```json
{
  "source": "local",
  "status": "ok",
  "message": null,
  "tickets": [
    {
      "source": "local",
      "id": "...",
      "reference": "INC-0001",
      "service": "payments-api",
      "severity": "SEV-2",
      "summary": "Checkout 503s",
      "status": "open",
      "createdBy": "alice",
      "createdAt": "2026-12-28T09:00:00+00:00",
      "resolvedBy": null,
      "resolvedAt": null,
      "canResolve": true
    }
  ]
}
```

| State | `source` | `status` | `tickets` | Meaning |
| --- | --- | --- | --- | --- |
| Ticketing disabled | `local` | `ok` | Local rows in the tenant | Existing demo behavior; `resolved` and `all` work against the local tracker |
| Ticketing enabled, read succeeded | `external` | `ok` | External open tickets | Local rows are not read or shown |
| Ticketing enabled, read failed | `external` | `unavailable` | Empty | Fixed safe message; no exception, URL or token detail; never local fallback |
| Ticketing enabled, `status=resolved` or `all` | `external` | `unsupported` | Empty | The external adapter reads open tickets only |

The `/Incidents` UI shows a **Source** badge (`Local database` or `External ticketing`) and an
availability badge (`Available`, `Unavailable` or `Open tickets only`). External tickets have no
local id and `canResolve: false`; the UI hides the local-only columns and the Resolve button. The
resolve endpoint `/api/admin/incidents/{id}/resolve` remains administrator-only, tenant-scoped and
local-only. No external resolve write action exists.

#### Telemetry adapter

`Integrations:Telemetry:Enabled` (default `false`) registers the read-only `HttpTelemetryReader`.
`GET {BaseUrl}/signals?service={service}` returns:

```json
{"signals":[{"kind":"alert","name":"HighErrorRate","status":"firing","value":"4.1%","summary":"5xx above threshold","observedAt":"2026-12-28T09:25:00Z"}]}
```

The adapter caps the list at `MaxSignals` and truncates each field. `get_incident_context` shows the
section as `Telemetry (source: telemetry):` with one line per signal, or
`Telemetry: unavailable; no telemetry signals were read.` on any non-success status, timeout,
oversized body (over the shared 1 MiB response cap), malformed response or missing `signals` array. An empty array is reported as `none reported`, not as
healthy. The token needs read-only access to the metrics, alerts or events endpoint. When disabled,
the section says `Telemetry: telemetry collection is not enabled.` Metrics record
`provider="telemetry"`, `operation="read"`, `outcome` and `reason`; reaching `MaxSignals` logs a limit
warning and records `limit_reached` with `outcome="succeeded"`.

The whole incident context observation is capped before it reaches the model, so large ticket or
signal responses cannot exceed the `Agent:MaxObservationChars` budget.

### Local adapter validation

`tests/Shared/LocalIntegrationServer.cs` is a test fixture that starts a real Kestrel HTTP server on
`http://127.0.0.1:<port>` (ephemeral port). It implements the documented contracts:

- `GET /tickets?status=open&service=...` and `POST /tickets`;
- `GET /signals?service=...`.

It can require a bearer token, return `503`, delay past the adapter timeout, return malformed JSON
or a missing ticket reference, and return more rows than the adapter limit. It records every
request so the tests check methods, paths, headers and the create body. No Docker, cloud service or
account is needed.

Run the real HTTP adapter validation:

```powershell
dotnet test tests/KnowledgeAgent.IntegrationTests/KnowledgeAgent.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~AdapterHttpValidationTests"
```

This covers ticket reads and creates, telemetry reads, bearer tokens, timeout and failure handling,
malformed responses and row/field limits over real HTTP requests. Response bodies over the shared
1 MiB byte cap, redirect refusal and malformed JSON structure are covered by the unit tests in
`tests/KnowledgeAgent.UnitTests/IntegrationTests.cs`.

### PostgreSQL and JWT test lanes

The PostgreSQL store tests in `tests/KnowledgeAgent.IntegrationTests/PostgresAgentRunStoreTests.cs`
run only when `KNOWLEDGE_TEST_POSTGRES` names a disposable test database, for example:

```powershell
$env:KNOWLEDGE_TEST_POSTGRES='Host=localhost;Port=5433;Database=knowledge_test;Username=knowledge;Password=local-development-only'
dotnet test tests/KnowledgeAgent.IntegrationTests/KnowledgeAgent.IntegrationTests.csproj -c Release
```

They apply migrations to that database and cover the conditional transitions, cancellation during
tool execution and recovery during tool execution against the real store. Without the variable each
test returns early. The JWT tests in
`tests/KnowledgeAgent.SecurityTests/JwtAuthenticationTests.cs` keep the API's real JWT bearer
configuration and point discovery at `tests/Shared/LocalOidcServer.cs`, a local discovery/JWKS
fixture; they check a valid token and rejection for a missing `tenant_id`, wrong issuer and wrong
audience.

Run the Incidents API and approval-path validation, which also uses the local HTTP server for
ticket reads and for `create_incident_ticket` approved through the normal inbox flow:

```powershell
dotnet test tests/KnowledgeAgent.SecurityTests/KnowledgeAgent.SecurityTests.csproj -c Release --filter "FullyQualifiedName~IncidentsSourceApiTests"
```

For a manual local demo, start any local service that implements the contracts above and set
`Integrations:Ticketing:BaseUrl` and `Integrations:Telemetry:BaseUrl` to its URL. The fixture itself
is test-only and stops when the test run ends.
