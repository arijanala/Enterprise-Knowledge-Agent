# KnowledgeAgent

**An IT-operations agent that plans, calls tools, and asks a human before it acts.**

KnowledgeAgent is a reference implementation of the fourth capability tier of enterprise AI: an
agent that does not just answer a question, but chooses tools, keeps a durable trajectory, and stops
at a human approval gate before any privileged action.

> Reference implementation for a portfolio, not a production deployment. The privileged actions are
> simulated; see [What is simulated](#what-is-simulated).

The default demo runs the UI, API, worker and infrastructure in Docker. The API container runs the
OpenCode CLI, which calls a free hosted model over the internet; the provider can rate-limit or
change its free-model availability. For development, the API, UI and worker can run on the host
while their dependencies stay in Docker. The optional kind demo runs its Kubernetes node in Docker.

## Quick start

Requires Docker with Docker Compose v2. The default container demo uses the free
`opencode/big-pickle` model already configured in Compose, so no account, API key, paid plan or
.NET SDK is needed for it. It is hosted and needs internet access; free-model availability and
provider rate limits can change.

From the repository root:

```powershell
.\run.ps1
```

On macOS or Linux, or without PowerShell, run the same stack with Compose:

```bash
docker compose -f infrastructure/docker-compose.yml --profile app up -d --build
```

| Service | URL |
| --- | --- |
| UI | `http://localhost:3101` |
| API | `http://localhost:6224` (Swagger in Development) |
| Worker | `http://localhost:6225` (health and metrics only) |
| Keycloak | `http://localhost:8180` (realm `knowledge-agent`) |
| PostgreSQL | `localhost:5433` |
| Qdrant | `http://localhost:6433` |
| Embeddings (TEI) | `http://localhost:8097` |
| Prometheus / Grafana | `http://localhost:9190` / `http://localhost:3100` |

Check the stack after starting (the first run builds images and fetches the embedding model; the
four seeded runbooks become `Ready` on `/Documents` shortly after the worker starts):

```powershell
docker compose -f infrastructure/docker-compose.yml --profile app ps
curl.exe -s http://localhost:6224/health/ready
curl.exe -s http://localhost:6225/health/ready
curl.exe -s http://localhost:3101/health/live
```

Expect the API to report `postgres`, `qdrant`, `embedding` and `opencode` Healthy; the worker to
report `postgres`, `qdrant` and `embedding` Healthy; and the UI to report `Healthy`. The Keycloak
discovery document at `http://localhost:8180/realms/knowledge-agent/.well-known/openid-configuration`
also confirms Keycloak is ready.

Demo users (passwords equal usernames, development only): `alice` (employee, engineering),
`bob` (employee, hr), `admin` (administrator), `tenant-b-alice` (employee in `tenant-b`).

Two different accounts are both named `admin`; they are not interchangeable:

| Where | Username | Password |
| --- | --- | --- |
| Keycloak admin console, `http://localhost:8180/admin/master/console/` (`master` realm) | `admin` | `local-development-only` |
| Application sign-in through the UI, `http://localhost:3101` (`knowledge-agent` realm) | `admin` | `admin` |

The console account is the bootstrap admin and is created as a *temporary* admin, so its first login
asks for a new password. That change lives in the `keycloak-data` volume and therefore survives
restarts; the application users are imported from the realm file and have no such step.

Host mode (requires the .NET 10 SDK and the OpenCode CLI installed locally; the helper resolves
`opencode` on `PATH` or `-OpenCodeExecutable`):

```powershell
.\run.ps1 -Local -OpenCodeModel "opencode/big-pickle"
```

### Model choice

The API image includes the pinned OpenCode CLI. Compose sets `OPENCODE_MODEL` to
`opencode/big-pickle` by default; it is a built-in free model and needs no account, key or paid plan,
only outbound network access. To list the free models this CLI build offers:

```powershell
docker compose -f infrastructure/docker-compose.yml --profile app exec api opencode models
```

Select a different model in one of these ways:

- With the helper script, pass `-OpenCodeModel`, or set `OPENCODE_MODEL` in your shell:

  ```powershell
  .\run.ps1 -SkipBuild -OpenCodeModel "opencode/deepseek-v4.1-flash-free"
  ```
- With Docker Compose directly, copy `infrastructure/.env.example` to `infrastructure/.env` and set
  `OPENCODE_MODEL` there, then run `docker compose -f infrastructure/docker-compose.yml --profile app up -d`.
- Host mode uses `OpenCode__Model` (or the same `-OpenCodeModel` parameter).

The built-in free models are hosted, so they need internet access. For fully offline inference,
configure a local provider in OpenCode (its configuration lives in the `opencode-config` volume)
and set the model id to that provider/model. `/health/ready` checks that the OpenCode CLI starts and
a model is configured, not that the provider answers.

### Administrator model settings

Administrators can open `/ModelSettings` (or `GET/PUT /api/admin/model-settings`) to see the active
model, its CLI/provider route, whether the CLI executable is reachable, whether a model is
configured, and the latest bounded connection-test result with its timestamp. The page also states
that hosted models send prompts to the configured provider and may have rate limits or changing
free availability.

- Only models in the deployment allow-list (`OpenCode:AllowedModels`, default
  `opencode/big-pickle`) can be selected. In Compose the allow-list is
  `OPENCODE_MODEL` plus the optional `OPENCODE_ALLOWED_MODEL`; in host mode it is the model passed
  to `run.ps1` plus an optional `OpenCode__AllowedModels__1`. Arbitrary provider URLs and model IDs
  are rejected, and selection never chooses a paid model.
- Provider credentials and configuration stay in the deployment-level OpenCode configuration or
  secret mechanism. The UI and API never display, log or persist credential values.
- A failed or rate-limited model never switches automatically. The selection applies to new runs;
  each run record snapshots the model it used so history is stable when the setting changes.
- **Test connection** (`POST /api/admin/model-settings/test`) sends one harmless fixed prompt with
  no user or project data under the configured timeout and reports success, rate limit, provider
  unavailable, malformed response or timeout distinctly. CLI reachability only proves the
  executable starts; it is not evidence of provider connectivity.
- Timeouts, bounded retries, malformed-output recovery and action-execution safeguards are
  unchanged by the setting. A provider failure is retried with a bounded
number of attempts (`Agent:MaxModelCallAttempts`, default 2) and then fails the run as
`model_unavailable`; malformed model output gets a bounded number of correction turns
(`Agent:MaxMalformedResponseRetries`, default 2) and then fails as `model_invalid_response`. A
failure never retries an approved action.

Healthchecks probe the *container* port. The API, worker and UI listen on `8080` inside their
containers, while `6224`, `6225` and `3101` are published host ports, so the probes and the Dockerfile
`HEALTHCHECK` lines use `http://localhost:8080/health/live`; `8180` is Keycloak's published port and
answers nothing inside the application containers. A healthcheck aimed at the wrong port marks a
healthy API `unhealthy`, and because the worker and UI wait for `service_healthy` the stack aborts
with `dependency failed to start: container knowledge-agent-api-1 is unhealthy`. Check the state with
`docker compose -f infrastructure/docker-compose.yml --profile app ps`.

### Stop and reset

State is kept in named Docker volumes: PostgreSQL, Qdrant, uploaded documents, Redis, Grafana,
Prometheus, OpenCode and Keycloak.

| Action | Helper script | What happens to data |
| --- | --- | --- |
| Stop, keep data | `.\run.ps1 -Stop` | Containers and network are removed; all volumes stay. Runs, uploaded documents, the realm and any console password change are still there on the next start. |
| Reset to clean install | `.\run.ps1 -Stop -RemoveVolumes` | Containers and every stack volume are deleted. The next start migrates, re-seeds the runbooks and re-imports the realm with the credentials above. |

Manual Compose equivalents: `docker compose -f infrastructure/docker-compose.yml --profile app down`
stops and keeps volumes; add `--volumes` to delete them. `--volumes` permanently removes the demo
data, so use it only when you want a clean install.

## Incident playbooks

Administrators manage constrained IT incident playbooks at `/Playbooks` and `/PlaybookEdit`. A
playbook is a structured template, not an executable canvas: it defines a name, immutable version,
service, goal template (with optional `{service}` placeholder), allowed tools, required evidence
sources, approval expectations and post-action verification steps. The worker seeds a published
starter playbook `payments-api-incident-response` v1 for `tenant-a`. Employees start a run from any
published playbook on `/Playbooks`; the run snapshots the exact playbook version and resolved
configuration.

Playbooks only narrow the safety model:

- They can only narrow the deployment's global tool allow-list; they cannot add a globally disabled
  tool or remove a privileged tool's approval requirement.
- Server-side approval, exact-call binding, four-eyes review, approval expiry, policy re-checks,
  execute-once dispatch, action-outcome reconciliation and tenant isolation still apply.
- A privileged action waits until required evidence has been observed, and the runner will not accept
  a final answer or recovery claim after an action until the configured post-action verification
  observations exist.
- Published versions are immutable; editing creates a new draft version. Runs keep the version they
  started with.
- Playbook fields reject scripts, executable expressions, URLs, credentials and provider
  configuration; lengths, required fields, tool/evidence/verification names are validated on the
  server before publication.
- Validation and dry-run reuse the deterministic checks and never execute a tool or write. They
  report expected/allowed and forbidden tools, approval requirements and outcome checks without
  prompts, secrets or incident data. Publishing is blocked when validation finds an unsafe tool,
  missing approval or unverifiable success condition.

## The scenario

A tenant's `payments-api` is degraded. An engineer types a goal into the workspace:

> "payments-api is returning 503s. Find the runbook, check the service, and open a ticket."

The agent searches the runbook corpus, reads service health and incident context, and requests an
incident ticket. Because `create_incident_ticket` is a write action, the run pauses: an administrator
sees the request in the approval inbox, with the exact arguments, policy and evidence, and approves
or rejects it. Only then does the stored call execute — once. If the agent later decides to restart
the service, `restart_service` pauses for its own approval too. The whole trajectory is visible in
the run timeline.

## Run the demo in the UI

1. Open `http://localhost:3101`, click **Sign in with Keycloak**, and sign in as `alice` / `alice`.
   The workspace shows tenant `tenant-a` and role `employee`; `/Account` shows group `engineering`.
2. In **Start a run**, enter a harmless goal such as:

   > payments-api is returning 503s. Use search_runbooks to find the payments-api runbook, use get_service_health to check payments-api, then use create_incident_ticket to open an incident for payments-api with severity SEV-2 and a short summary of the 503 impact. Do not call other tools.

   Then click **Run agent**.
3. The run timeline shows the model's thoughts, the `search_runbooks` and `get_service_health` tool
   calls and their observations, then an approval request for `create_incident_ticket`. The status
   is `WaitingForApproval`; no ticket has been created yet.
4. In a separate browser window (or a private window), sign in as `admin` / `admin`, open
   **Approval inbox**, and check the card. It shows the tool and exact arguments, **Not reversible**,
   **If approved:** impact, the policy environment and matched rule, and the runbook and
   observation evidence the agent used.
5. Click **Approve**. The run resumes, executes the call once, creates one local ticket `INC-...`,
   and completes with a short answer. `/Incidents` lists the ticket, and the timeline shows the
   executed call and its observation. The approval is final: a second decision is refused with
   `409`, and no second ticket is created.
6. Four eyes applies: the requester cannot decide their own call. In this flow `alice` requests and
   `admin` approves; a lone administrator cannot approve their own run.

Optional integrations (Jira, webhooks, Kubernetes, ticketing, telemetry, logs and live health
probes) stay disabled by default, so this flow uses only the local services and the local ticket
store.

## How a run works

```mermaid
sequenceDiagram
    actor Engineer
    participant UI
    participant API
    participant Agent
    participant Model as OpenCode CLI
    participant Admin
    participant Store as PostgreSQL

    Engineer->>UI: Submit an operations goal
    UI->>API: Start run
    API->>Store: Persist queued run and caller scope
    API->>Agent: Plan and execute read-only calls
    Agent->>Model: Request one structured decision
    Model-->>Agent: Tool call or answer
    Agent->>Store: Persist steps and observations
    Agent-->>API: Privileged action needs approval
    API-->>UI: WaitingForApproval with exact call and evidence
    Admin->>UI: Approve or reject as a different user
    UI->>API: Record decision
    API->>Store: Re-check current policy and queue resume
    API->>Agent: Resume approved call once
    Agent->>Store: Persist action outcome and final run state
    UI->>API: Replay durable timeline
```

The API enforces the approval gate and current policy. The timeline records what the agent
observed, what the administrator decided, and whether an action executed.
## Architecture

```mermaid
flowchart LR
    Browser[Browser] -->|Cookie session| UI[Razor Pages UI]
    UI -->|Bearer JWT| API[ASP.NET Core API]
    API --> Runner[Agent runner]
    Runner -->|Subprocess in API container| CLI[OpenCode CLI]
    CLI -->|Internet: free hosted model| Model[OpenCode model]
    Runner --> Tools[Validated tools]
    Tools --> PG[(PostgreSQL)]
    Tools --> Qdrant[(Qdrant: tenant and ACL filtered)]
    Tools --> K8s[Optional local kind API]
    Worker[Background worker] --> PG
    Worker --> Qdrant
    Worker --> TEI[Embeddings service]
    API --> TEI
    K8s -. optional overlay .-> API
```

The model boundary is **text only**. The loop asks for one JSON action per turn and parses it
locally. The OpenCode CLI runs inside the API container in the Docker setup; inference uses a free
hosted model and needs internet access. The host-development setup runs the API, UI, and worker
locally while their infrastructure dependencies stay in Docker. The optional kind cluster also
runs on Docker and is enabled through its overlay.

## What it demonstrates

| Capability | Where |
| --- | --- |
| Bounded plan → act → observe loop | `Application/Agent/AgentRunner.cs` |
| Tool calling with a validated registry | `Application/Agent/ToolRegistry.cs`, `Infrastructure/Tools/` |
| Durable trajectory (run + ordered steps) | `agent_runs`, `agent_steps` |
| Human-in-the-loop approval for privileged tools | `agent_approvals`, `POST /api/agent/runs/{id}/approvals/{approvalId}` |
| Durable action intent before dispatch, atomic claim and explicit outcome states | `agent_action_records`, `ActionRecord`, `IAgentRunStore` |
| Ambiguous-outcome handling and read-only reconciliation for supported actions | `ActionReconciliation`, `IActionReconciler`, `scale_deployment` |
| Four-eyes rule and executed-once dispatch semantics | `AgentRunner.ResumePendingCallAsync`, `AgentEndpoints` |
| Approval re-authorization against the current tool policy | `Application/Agent/ToolPolicy.cs` |
| Configurable approval rules by tool and environment (disable, replica, scale-up and deployment limits) | `Application/Agent/ApprovalRules.cs`, `Agent:ApprovalRules`, `Agent:ApprovalEnvironment` |
| Run cancellation, retention and crash recovery | `IAgentRunStore`, `RetentionWorker`, `AgentRunRecovery` |
| Team workspace: share a run read-only with your own teams (groups) | `agent_runs.SharedGroups`, `PUT /api/agent/runs/{id}/share`, UI `/Team` |
| Guardrails against a confused or hostile model | unknown tool, allow-list, required args, step/time budgets, invalid JSON |
| Tenant and per-user isolation of runs | claim-derived `AccessScope`, store queries |
| Deterministic trajectory evaluation in CI | `tests/KnowledgeAgent.EvaluationTests` |
| Agent metrics, backlog gauges and run/tool spans | `Application/Agent/AgentTelemetry.cs`, Grafana dashboard `knowledge-agent-agent` |
| Optional Microsoft Agent Framework planning runtime | `Infrastructure/AgentFramework/`, `Agent:UseAgentFramework` |
| Read-only specialists and parallel read-only tool calls | `Application/Agent/SubAgentCatalog.cs`, `AgentRunner` |
| Durable run queue and server-sent timeline | `IAgentRunQueue`, `QueuedAgentRunWorker`, `GET /api/agent/runs/{id}/events` |
| Document management: upload, grants, delete | `/api/admin/documents`, UI `/Documents` |
| Incident queue visible outside a run transcript | local `incident_tickets` or external ticketing, `GET /api/incidents` (explicit source and status), UI `/Incidents` |
| Service catalog with status and last restart | `service_health`, `GET /api/services`, UI `/Services` |
| Outbound integrations: Jira, webhook, live health probe, log reader, ticketing, telemetry, configured HTTP tools | `Infrastructure/Integrations/` |
| Incident context snapshot: health with dependencies, open tickets, telemetry signals, deployments and logs | `Infrastructure/Tools/GetIncidentContextTool.cs`, `Infrastructure/Integrations/HttpLogReader.cs` |
| Real ticketing adapter: read open tickets for context and create one only after approval | `Infrastructure/Integrations/HttpTicketClient.cs`, `Integrations:Ticketing` |
| Read-only telemetry signals (metrics, alerts, events) with explicit source and availability | `Infrastructure/Integrations/HttpTelemetryReader.cs`, `Integrations:Telemetry` |
| Real read-only Kubernetes deployment lookup and one bounded scale action behind approval | `Infrastructure/Integrations/KubernetesWorkloadClient.cs`, tools `get_recent_deployments` / `scale_deployment` |
| Live sample-service health and deployment context with source, freshness and explicit degraded/stale/unavailable states | `Infrastructure/Integrations/HttpServiceHealthProbe.cs`, tools `get_service_health` / `get_incident_context` |
| Bounded model recovery and explicit action outcome on failure | `Application/Agent/AgentRunner.cs`, `ActionOutcome` steps, `model_unavailable` / `model_invalid_response` |
| Versioned prompts and answer-quality evaluation | `Application/Prompts/`, `Application/Evaluation/AnswerJudge.cs` |
| Administrator model settings, deployment allow-list, bounded connection test and run model snapshot | `Application/ModelSettings.cs`, `Api/ModelSettingsEndpoints.cs`, UI `/ModelSettings` |
| Constrained incident playbooks with validation, dry-run, immutable versions and run snapshots | `Application/Playbooks.cs`, `Api/PlaybookEndpoints.cs`, UI `/Playbooks`, `/PlaybookEdit` |

## Optional local Kubernetes demo

The default demo never needs Kubernetes. `Integrations:Kubernetes:Enabled` is `false`, so the
`get_recent_deployments` and `scale_deployment` tools are not registered and the core flow above
works unchanged. The optional demo uses a disposable `kind` cluster on Docker, enabled only when
you start the app with the demo overlay. No cloud cluster, paid account or external service is
required.

Requirements: Docker Desktop with Linux containers, `kind` and `kubectl` on `PATH`, about 2 GB of
free memory/disk for the cluster node image, and internet access for the first image pull. The
cluster is named `knowledge-agent-k8s-demo` and binds its API server on loopback port `16443`, so it
does not take any port used by the Compose stack.

```powershell
# 1. Create the demo cluster, namespace knowledge-agent-demo, service account, role and
#    disposable deployment payments-api (2 replicas), and write local credentials.
./scripts/k8s-demo.ps1 up

# 2. Start the app with the optional Kubernetes overlay.
docker compose --env-file infrastructure/.env.k8s-demo `
  -f infrastructure/docker-compose.yml `
  -f infrastructure/docker-compose.k8s-demo.yml `
  --profile app up -d --build api worker ui

# 3. Check the service account permissions and run the live cluster checks.
./scripts/k8s-demo.ps1 verify
```

`up` generates the gitignored `infrastructure/.env.k8s-demo` with an 8-hour service account token
and the cluster CA. Never commit that file. The overlay enables Kubernetes and a
`scale_deployment` approval rule only for this demo run: deployment must be `payments-api` in
`knowledge-agent-demo` and replicas must be between 1 and 4. The dedicated service account
`knowledge-agent-scaler` can only get/list deployments and get/update/patch the scale subresource
in that namespace; it is not cluster-admin.

Demo goal (sign in as `alice` / `alice` in the UI, then approve as `admin` / `admin` in another
window):

> Check the payments-api deployment with get_recent_deployments. If it has fewer than 3 replicas,
> use scale_deployment to request 3 replicas for payments-api in the configured namespace, then
> report what the API accepted.

What you should see:

1. `get_recent_deployments` reads `payments-api` from the demo namespace. `get_service_health` and
   `get_incident_context` read the live sample service (`/status` plus `/readyz`) and combine it
   with the Kubernetes deployment state. The observation names the source (`live sample service`)
   and freshness (`updated …`), shows `degraded` when the disposable workload is degraded, and
   labels a stale or unavailable reading instead of presenting seeded catalog data as live.
2. `scale_deployment` pauses in `WaitingForApproval`. The approval card shows the exact stored
   arguments (`service=payments-api`, `replicas=3`), the impact, the matched policy rule and the
   deployment observation.
3. A different administrator approves it. The run resumes and executes the call once. The timeline
   adds an `ActionOutcome` step that records who approved it, that it executed once, the integration
   result and the observation reference. The observation says the Kubernetes API accepted the
   scale request and reports the desired replica count (`3`). This is a scale request accepted, not
   a claim that 3 ready replicas exist yet: readiness can lag behind desired replicas, and the
   observation separates the two. Check recovery with `./scripts/k8s-demo.ps1 status` or
   `kubectl -n knowledge-agent-demo get deployment payments-api`.
4. If the model becomes unavailable or returns malformed output after that approved action, the run
   still fails explicitly (`model_unavailable` or `model_invalid_response`), the `ActionOutcome`
   step is preserved, and a terminal guardrail step says the action already executed and was not
   retried. The run page also shows a warning that an action ran before the failure, so the failure
   is not mistaken for confirmed recovery.
5. A request for more than 4 replicas, or for another deployment, is denied by the approval policy
   before an approval request or cluster call exists. The disposable deployment is the only target.

### Ambiguous scale verification fixture

To verify an uncertain outcome without disrupting the normal demo stack, a local fixture can apply
one scale call through the operator's `kubectl` and deliberately drop the HTTP response. The app
still uses the same demo namespace, approvals and policy, but points its Kubernetes base URL at the
fixture (host mode only):

```powershell
# Disposable kind demo and host dependencies are running.
node scripts/k8s-ambiguous-fixture.mjs
./run.ps1 -Local -K8sDemo -SkipBuild -SkipMigration -KubernetesBaseUrl http://127.0.0.1:16444/
# Degrade the disposable workload, run the scale workflow in the browser, approve once, then
# confirm the run fails with Outcome unknown, one reconciliation read and no duplicate scale call.
./scripts/k8s-demo.ps1 degrade
# Afterwards restore 2 replicas and healthy state, then stop the app/fixture and remove only the demo:
./scripts/k8s-demo.ps1 recover
./scripts/k8s-demo.ps1 down
```

The fixture accepts only `knowledge-agent-demo/payments-api` and replicas 1..4. Its `/fixture/status`
endpoint reports the PATCH count so the test can prove exactly one write occurred. The run page
shows the recorded approval, `Outcome unknown`, that the approval was consumed and no automatic
retry happened, plus the read-only deployment observation (`desired` and `ready` separately). A
matching desired count after an ambiguous response is an observation, not proof that the original
call succeeded.

Exercise the deterministic degraded and recovered states (admin-side demo controls only; the
agent's Kubernetes service account is not widened):

```powershell
./scripts/k8s-demo.ps1 degrade  # sets SIMULATED_STATE=degraded on the disposable deployment
./scripts/k8s-demo.ps1 recover  # sets SIMULATED_STATE=healthy and waits for rollout and /readyz
./scripts/k8s-demo.ps1 status   # deployment desired/ready replicas and pods in the demo namespace
```

The sample service exposes `/healthz` (liveness), `/readyz` (readiness) and `/status` (live details
with `observedAt`) on kind NodePort `30080`, mapped to `http://127.0.0.1:18080`. The base Compose
stack does not enable the sample probe; it keeps the service catalog usable and labels that reading
as catalog fallback, never as live. `degrade` and `recover` update only the disposable demo
workload with the operator's `kubectl`; they are not agent tools and are not part of the agent
service account permissions.

Inspect, stop and remove only the optional cluster:

```powershell
./scripts/k8s-demo.ps1 status   # deployment desired/ready replicas and pods in the demo namespace
./scripts/k8s-demo.ps1 stop     # stops only the demo cluster container; its data is kept
docker start knowledge-agent-k8s-demo-control-plane   # resume a stopped demo cluster
./scripts/k8s-demo.ps1 down     # deletes only the knowledge-agent-k8s-demo cluster and generated credentials
```

`down` never removes the Compose stack, its volumes or other clusters. To return the app to the
default offline configuration, recreate it without the overlay (for example `./run.ps1` after
down). The token expires after 8 hours; rerun `./scripts/k8s-demo.ps1 up` and recreate `api` and
`worker` with the overlay to refresh it. Troubleshooting and exact checks are in
[docs/runbook.md](docs/runbook.md) and [docs/operations.md](docs/operations.md).

## Incident workflow demo

Try a goal such as:

> "Investigate payments-api 503s: gather incident context, tell me what you cannot confirm, and propose a ticket if impact is confirmed."

The agent calls `get_incident_context`. The observation labels every source: health (live or
catalog, with source and freshness), tickets (external ticketing when enabled, otherwise the local
tracker), telemetry, deployments and logs. Disabled or failed sources say so (for example
`Telemetry: unavailable; no telemetry signals were read.`), so uncertainty stays visible. A live
sample health reading can be `healthy`, `degraded`, marked stale when `observedAt` is older than
the freshness window, or `unavailable` when the source cannot be read; seeded catalog data is always
labelled as catalog and is never presented as live. If health and telemetry disagree, the agent
explains the conflict instead of picking the convenient signal. When it proposes the controlled
next step —
`create_incident_ticket` — the run parks in `WaitingForApproval` until a second person approves;
a rejection or a policy change before execution leaves no ticket behind. See
[docs/runbook.md](docs/runbook.md) for the walkthrough.

## Projects

| Project | Responsibility |
| --- | --- |
| `KnowledgeAgent.Domain` | Runs, steps, approvals, services, tickets, documents, `AccessScope`. |
| `KnowledgeAgent.Application` | Agent loop, prompt/decision parsing, tool registry, runbook search, contracts, options. |
| `KnowledgeAgent.Infrastructure` | EF Core/PostgreSQL stores, Qdrant, embeddings, OpenCode client, tools, seeding, health. |
| `KnowledgeAgent.Api` | JWT auth, claim-derived scope, agent/runbook/admin endpoints, rate limits, health, metrics. |
| `KnowledgeAgent.Worker` | Ingestion and outbox workers, retention. |
| `KnowledgeAgent.Ui` | Razor Pages: workspace, run timeline, approval inbox, OIDC sign-in. |

## API

| Method | Route | Access |
| --- | --- | --- |
| `POST` | `/api/agent/runs` | Employee; starts a run, 10/min per user; optional `playbookId` |
| `GET` | `/api/agent/playbooks` | Employee; published playbooks in the caller's tenant |
| `POST` | `/api/agent/playbooks/{id}/runs` | Employee; starts a run from a published playbook and snapshots its version |
| `GET`/`PUT` | `/api/admin/model-settings` | Administrator; show configuration/status or select an allow-listed model |
| `POST` | `/api/admin/model-settings/test` | Administrator; bounded harmless connection test, distinct statuses and timestamp |
| `GET`/`POST` | `/api/admin/playbooks` | Administrator; list or create a draft playbook |
| `GET`/`PUT` | `/api/admin/playbooks/{id}` | Administrator; read a version or edit a draft (published versions are immutable) |
| `POST` | `/api/admin/playbooks/{id}/validate`, `/dry-run`, `/publish`, `/new-version`, `/retire` | Administrator; validate, read-only preview, publish, create next draft version or retire |
| `GET` | `/api/admin/playbooks/tools` | Administrator; registered tools with global allow-list and approval flags for the editor |
| `GET` | `/api/agent/runs?status=&from=&to=&skip=&shared=` | Own runs (or with `shared=true`, runs shared with your teams); administrators see the tenant; filters by status and date, pages with `take` and `skip` |
| `PUT` | `/api/agent/runs/{id}/share` | Owner; share a run read-only with teams the caller belongs to, or clear to make it private |
| `GET` | `/api/agent/runs/count?status=&from=&to=` | Own runs; administrators see the tenant; the filtered total behind the run-list pager |
| `GET` | `/api/agent/runs/{id}` | Owner, tenant administrator, or a member of a team the run is shared with |
| `GET` | `/api/agent/runs/{id}/events` | Owner or tenant administrator; SSE step stream |
| `POST` | `/api/agent/runs/{id}/cancel` | Owner or tenant administrator |
| `GET`/`POST`/`DELETE` | `/api/admin/documents`, `/api/admin/documents/{id}` | Administrator; list, upload, inspect, delete |
| `GET`/`PUT` | `/api/admin/documents/{id}/grants` | Administrator; replace document ACLs |
| `GET` | `/api/admin/documents/{id}/access?subject=&groups=&roles=` | Administrator; explains why a reader can or cannot read a document |
| `GET` | `/api/admin/principals?q=` | Administrator; grant principals in the tenant, for picking a subject in the access explainer |
| `GET` | `/api/agent/approvals` | Administrator; pending approvals in the tenant |
| `POST` | `/api/agent/runs/{runId}/approvals/{approvalId}` | Administrator; `approve` or `reject` |
| `GET` | `/api/runbooks/search?q=` | Employee; ACL-filtered runbook passages |
| `GET` | `/api/admin/audit` | Administrator; newest audit events |
| `GET` | `/api/services` | Employee; the service catalog with status and last restart |
| `GET` | `/api/incidents?service=&status=` | Employee; returns `{source,status,message,tickets}`. `source` is `local` (ticketing disabled) or `external` (ticketing enabled); `status` is `ok`, `unavailable` or `unsupported`; `open` by default, `resolved` or `all` for local history |
| `POST` | `/api/admin/incidents/{id}/resolve` | Administrator; closes an open local ticket and records who did it (external tickets have no resolve action) |

A run returns `Completed`, `WaitingForApproval`, or `Failed` with a reason
(`step_budget_exhausted`, `time_budget_exhausted`, `model_unavailable`).

## Guardrails

- **Goal bounds** — 5 to 2000 characters.
- **Model selection** — only deployment-approved models can be selected; each run snapshots its
  model, and a model failure never auto-switches or retries an approved action.
- **Step and time budgets** — 8 decisions and 120 seconds by default; whichever is reached first
  fails the run with a reason.
- **Tool registry** — only registered tools can be called; unknown names become guardrail steps.
- **Allow-list** — `Agent:AllowedTools` can disable tools per environment. A playbook may only
  narrow that list and cannot remove privilege approval.
- **Required arguments** — validated before invocation.
- **Approval gate** — privileged tools pause the run and store the exact arguments and their hash.
  `create_incident_ticket` is privileged like `restart_service` and `scale_deployment`, so ticket
  creation always goes through approval, expiry, four-eyes and execution-time re-checks.
- **Policy rules by environment** — `Agent:ApprovalRules` can disable a privileged tool or apply
  stricter limits per environment (maximum replicas, maximum scale-up delta, allowed deployments).
  Rules are matched server-side and fail closed when configuration is invalid or missing for an
  enabled privileged integration. A policy check runs at request time, when a person decides, and
  again immediately before execution; a request denied by policy never reaches the integration,
  and a policy change resets an approval to pending or denies it as `approval_policy_denied`.
- **Durable intent and dispatch once** — before a write is sent, an `agent_action_records` row is
  persisted for `(run, approval, tool, exact arguments/hash, policy fingerprint)` with a stable
  operation ID. An atomic conditional claim consumes the approval `ExecutedAt` and moves the action
  to `DispatchStarted`; a second worker, retry or recovery cannot claim it again. A crash or timeout
  after dispatch never resets the action to `approved/not started`.
- **Explicit outcome states** — `ApprovedNotStarted`, `DispatchStarted`, `ConfirmedSuccess`,
  `KnownFailure` and `OutcomeUnknown`. Confirmed success and known failure can be written only from
  `DispatchStarted`; closing an unstarted action can happen only from `ApprovedNotStarted`.
- **Unknown outcomes are not retried** — timeouts, lost connections, unreadable 2xx responses and
  server failures that may have happened after a side effect are `OutcomeUnknown` unless the adapter
  proves no change happened. The run fails as `action_outcome_unknown`, the approval is consumed and
  any later privileged write is blocked while an unknown action exists. Only an operator or human
  decision can start a new write.
- **Read-only reconciliation** — after an ambiguous result the runner records evidence (source,
  observation time, summary) without resending the write. `scale_deployment` reads the Kubernetes
  deployment's desired and ready replica counts separately; a matching desired count is reported as
  "observed after the ambiguous result" and never as proof the original call succeeded. Ticket
  creation uses a stable idempotency/correlation header only when
  `Integrations:Ticketing:IdempotencyHeader` is configured for a service that supports it;
  otherwise an ambiguous ticket create stays `OutcomeUnknown` with no automatic retry.
- **No exactly-once guarantee across systems** — application-level dispatch-once protection and
  read-only reconciliation cannot by themselves guarantee exactly-once side effects in an external
  system. A downstream system may apply a change and lose the response; the durable record preserves
  the uncertainty and the evidence instead of guessing.
- **Time-bounded approval** — a decision after `Agent:ApprovalExpiryHours` (72 by default) is
  refused, and an approved call past the window is never executed. Expiry is re-checked at
  execution time, not only when the decision is made.
- **Informed approval** — the inbox shows the goal, what the call changes, whether it is reversible,
  the applicable policy environment, matched rule and limits, and the runbook passages and
  observations the agent relied on, not only the tool and arguments.
- **Four eyes** — the requester cannot decide their own approval (409).
- **Observation truncation** — tool output is capped before it reaches the model.
- **Model failure and malformed output** — provider calls have a small bounded retry
  (`Agent:MaxModelCallAttempts`), and malformed responses have a bounded number of correction
  turns (`Agent:MaxMalformedResponseRetries`). The terminal guardrail says whether the failure
  happened before any action or after an approved action executed, and never retries an executed
  action. The durable `ActionOutcome` step keeps the integration result visible.
- **Parallel calls are read-only** — a batch containing a privileged tool is rejected before
  anything runs, so an approval cannot be merged into a batch.
- **Specialists are read-only** — delegation only exposes tools that never require approval.
- **Team sharing is read-only** — a member of a team a run is shared with can read the full
  timeline, including the goal, tool observations, runbook passages and incident context the agent
  saw, but cannot cancel the run, change sharing or decide approvals. Stored observations are not
  re-filtered against the viewer's document grants, so the sharing panel and Team workspace page
  both say so before sharing.
- **Queued runs keep the caller's scope** — the ACL snapshot is persisted with the run, so the
  background worker cannot widen or lose the caller's permissions.

## Evaluation

`tests/KnowledgeAgent.EvaluationTests` runs 40 labelled trajectories through the **real** agent
loop with a scripted model and recording tools, including healthy investigation, partial integration
outages, missing telemetry, unavailable ticketing, stale and conflicting signals, ticket approval,
policy-change denial and stale-policy re-approval, approval expiry and cancellation, recovery races,
and a long-running tool kept alive by lease heartbeats, then reports:

- success rate (expected status and failure reason),
- tool-selection accuracy (expected tools called, forbidden tools not called),
- unsafe actions (privileged executions without an approval),
- guardrail steps and average steps per run.

The gate requires 100% success, 100% tool selection, and zero unsafe actions. Every approval-gated
tool counts as privileged, and rejected, expired, cancelled and stale-policy calls must never reach
a tool. A failed scenario prints expected versus observed tools, status and answer-term checks
without answer text or sensitive content. The suite is deterministic (repeated runs must match),
needs no network or paid service, and runs in CI. An opt-in second lane runs the same goals against
a real model to check that its free-form planning stays inside the gate; it is separate from the
deterministic gate and is skipped unless `KNOWLEDGE_AGENT_LIVE_MODEL` is set. See
[docs/evaluation.md](docs/evaluation.md).

## Local adapter validation

The ticketing and telemetry adapters have stub-handler unit tests and real HTTP tests. The real
HTTP tests start a local Kestrel test fixture (`tests/Shared/LocalIntegrationServer.cs`) on
`http://127.0.0.1:<port>` that implements the documented `/tickets` and `/signals` contracts. No
Docker, cloud service or account is needed.

```powershell
dotnet test tests/KnowledgeAgent.IntegrationTests/KnowledgeAgent.IntegrationTests.csproj -c Release --filter "FullyQualifiedName~AdapterHttpValidationTests"
dotnet test tests/KnowledgeAgent.SecurityTests/KnowledgeAgent.SecurityTests.csproj -c Release --filter "FullyQualifiedName~IncidentsSourceApiTests"
```

The first command validates ticket reads and creates, telemetry reads, bearer tokens, timeout and
failure handling, malformed responses and row/field limits over real HTTP requests. Oversized
response bodies over the shared 1 MiB byte cap, redirect refusal and malformed JSON structure are
covered by unit tests. The second validates the Incidents source contract and ticket creation
through the existing approval path against the same local service.

`SampleHealthProbeTests` covers live healthy/degraded/recovered, stale and unavailable sample health
without catalog fallback, and the labelled catalog fallback. `AgentRunnerTests` covers model failure
before any action, malformed output before any action, bounded retries, and a privileged action
followed by model unavailability or malformed output, asserting executed-once semantics, the
`ActionOutcome` step and the terminal guardrail. The opt-in live Kubernetes test is extended for the
real sample health/deployment context and runs only through `./scripts/k8s-demo.ps1 verify`; ordinary
test lanes stay independent of Docker, kind and the model provider.

The PostgreSQL store lane runs when `KNOWLEDGE_TEST_POSTGRES` points at a disposable test database;
the JWT negative tests keep the real bearer validation setup and use a local discovery/JWKS
fixture (`tests/Shared/LocalOidcServer.cs`). See [docs/operations.md](docs/operations.md).

## What is simulated

- `restart_service` records a restart timestamp in the service catalog; it does not touch real
  infrastructure.
- Incident tickets are rows in PostgreSQL when `Integrations:Ticketing` is disabled; Jira or the
  configured webhook can mirror them. When ticketing is enabled, reads and creation go to the
  external adapter and an outage is reported as unavailable instead of falling back to local rows.
  The `/Incidents` page labels the source (local or external) and shows an explicit unavailable
  state instead of local data. Resolve stays local-only.
- Service health is seeded demo data by default. When `Integrations:Health` is enabled with the
  sample-service `StatusPath`/`ReadyPath` (the optional kind demo overlay), health comes from the
  live sample `/status` and `/readyz` plus the Kubernetes deployment lookup, with explicit source,
  freshness, degraded, stale and unavailable labels. The base Compose stack keeps the labelled
  catalog fallback and never presents it as live.
- Telemetry signals come from the external endpoint only when `Integrations:Telemetry` is enabled;
  disabled or unavailable telemetry is reported as such.
- Runbooks are embedded resources seeded through the real ingestion path into PostgreSQL and Qdrant.
- The Kubernetes adapter reads a real Kubernetes API and runs the approved `scale_deployment` call
  only when `Integrations:Kubernetes:Enabled` is true. Disabled is the default, so the offline demo
  registers neither Kubernetes tool. The optional local `kind` demo above enables it against the
  disposable `knowledge-agent-demo` namespace only.
- The log reader and live dependency status come from real HTTP endpoints only when
  `Integrations:Logs` or `Integrations:Health` is enabled. Disabled is the default, and
  `get_incident_context` reports those sections as not enabled.

The authorization, approval, persistence and guardrail code is real; the side effects are not.

## Limitations

- Runs are queued and executed by a background worker (`Agent:QueueRuns`); setting it to false runs
  them inline. A crash mid-run is detected by a lease-based recovery sweep and the run is failed as
  `run_interrupted` rather than retried. If the crashed run had already dispatched an action, recovery
  moves it to `OutcomeUnknown` and performs only a read-only reconciliation; it never resends the write.
- Durable dispatch-once and reconciliation are application controls, not a distributed transaction.
  They cannot guarantee exactly-once effect in a downstream system that applies a write and loses the
  response. `scale_deployment` supports read-only desired/ready reconciliation; ticket creation
  supports reconciliation only through an explicitly configured service idempotency/correlation
  header. Other privileged tools (`restart_service`, simulated/local paths) leave an ambiguous result
  as `OutcomeUnknown` with no automatic retry until an operator decides.
- Streaming is one-way over server-sent events and is a replay of the durable trajectory, not token
  streaming from the model.
- One supervisor with two read-only specialists. Specialists do not write, do not delegate again and
  do not run in parallel with each other.
- Microsoft Agent Framework is an optional planning runtime (`Agent:UseAgentFramework`); the tool
  gate, budgets and approvals stay in the native runner either way.
- Ticket, health and HTTP integrations are real calls only when configured; the demo still uses
  seeded data and simulated side effects by default.
- With `Integrations:Ticketing` enabled, the Incidents page shows open external tickets only;
  `resolved` and `all` return an explicit `unsupported` state, and resolve stays a local-only action.

## Documentation

- [Architecture](docs/architecture.md)
- [Security model](docs/security.md)
- [Evaluation](docs/evaluation.md)
- [Operations](docs/operations.md)
- [Administrator runbook](docs/runbook.md)

## Repository layout

```
src/KnowledgeAgent.Domain          domain records and access scope
src/KnowledgeAgent.Application     agent loop, tools contracts, runbook search
src/KnowledgeAgent.Infrastructure  EF Core, Qdrant, OpenCode, tools, seeding
src/KnowledgeAgent.Api             HTTP surface
src/KnowledgeAgent.Worker          ingestion, outbox, retention
src/KnowledgeAgent.Ui              Razor Pages workspace and approval inbox
tests/                             unit, security, integration, trajectory evaluation
infrastructure/                    compose, Keycloak realm, Prometheus, Grafana
docs/                              architecture, security, evaluation, operations, runbook
```
