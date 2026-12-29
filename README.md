# KnowledgeAgent

**An IT-operations agent that plans, calls tools, and asks a human before it acts.**

KnowledgeAgent is a reference implementation of the fourth capability tier of enterprise AI: an
agent that does not just answer a question, but chooses tools, keeps a durable trajectory, and stops
at a human approval gate before any privileged action.

> Reference implementation for a portfolio, not a production deployment. The privileged actions are
> simulated; see [What is simulated](#what-is-simulated).

## What it demonstrates

| Capability | Where |
| --- | --- |
| Bounded plan → act → observe loop | `Application/Agent/AgentRunner.cs` |
| Tool calling with a validated registry | `Application/Agent/ToolRegistry.cs`, `Infrastructure/Tools/` |
| Durable trajectory (run + ordered steps) | `agent_runs`, `agent_steps` |
| Human-in-the-loop approval for privileged tools | `agent_approvals`, `POST /api/agent/runs/{id}/approvals/{approvalId}` |
| Four-eyes rule and executed-once semantics | `AgentRunner.ResumePendingCallAsync`, `AgentEndpoints` |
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
| Versioned prompts and answer-quality evaluation | `Application/Prompts/`, `Application/Evaluation/AnswerJudge.cs` |

## The scenario

A tenant's `payments-api` is degraded. An engineer types a goal into the workspace:

> "payments-api is returning 503s. Find the runbook, check the service, and open a ticket."

The agent searches the runbook corpus, reads service health and incident context, and requests an
incident ticket. Because `create_incident_ticket` is a write action, the run pauses: an administrator
sees the request in the approval inbox, with the exact arguments, policy and evidence, and approves
or rejects it. Only then does the stored call execute — once. If the agent later decides to restart
the service, `restart_service` pauses for its own approval too. The whole trajectory is visible in
the run timeline.

## Incident workflow demo

Try a goal such as:

> "Investigate payments-api 503s: gather incident context, tell me what you cannot confirm, and propose a ticket if impact is confirmed."

The agent calls `get_incident_context`. The observation labels every source: health (live or catalog),
tickets (external ticketing when enabled, otherwise the local tracker), telemetry, deployments and
logs. Disabled or failed sources say so (for example `Telemetry: unavailable; no telemetry signals
were read.`), so uncertainty stays visible. If health and telemetry disagree, the agent explains the
conflict instead of picking the convenient signal. When it proposes the controlled next step —
`create_incident_ticket` — the run parks in `WaitingForApproval` until a second person approves;
a rejection or a policy change before execution leaves no ticket behind. See
[docs/runbook.md](docs/runbook.md) for the walkthrough.

## Architecture

```
Browser ──cookie──> UI (Razor Pages) ──Bearer JWT──> API (ASP.NET Core)
                                                      │
                                                      ├──> AgentRunner ──> IAgentModel (OpenCode CLI / any text model)
                                                      │        │
                                                      │        └──> tools ──> runbook search, service health,
                                                      │                       incident tickets, restart (approval)
                                                      │
                                                      ├──> PostgreSQL  (runs, steps, approvals, services, tickets,
                                                      │                 documents, grants, audit)
                                                      ├──> Qdrant      (runbook chunks, tenant + ACL filtered)
                                                      └──> TEI/BGE     (embeddings)

Worker ──> PostgreSQL (ingestion queue, outbox, retention)
```

The model boundary is **text only**. The loop asks for one JSON action per turn and parses it
locally, so the same code works with the OpenCode CLI, a local OpenAI-compatible server, or a
scripted model in tests. The native loop is the default and stays inspectable; Microsoft Agent
Framework can be enabled as the planning runtime without moving the approval gate out of the runner.

## Projects

| Project | Responsibility |
| --- | --- |
| `KnowledgeAgent.Domain` | Runs, steps, approvals, services, tickets, documents, `AccessScope`. |
| `KnowledgeAgent.Application` | Agent loop, prompt/decision parsing, tool registry, runbook search, contracts, options. |
| `KnowledgeAgent.Infrastructure` | EF Core/PostgreSQL stores, Qdrant, embeddings, OpenCode client, tools, seeding, health. |
| `KnowledgeAgent.Api` | JWT auth, claim-derived scope, agent/runbook/admin endpoints, rate limits, health, metrics. |
| `KnowledgeAgent.Worker` | Ingestion and outbox workers, retention. |
| `KnowledgeAgent.Ui` | Razor Pages: workspace, run timeline, approval inbox, OIDC sign-in. |

## Quick start

Requires .NET 10 SDK, Docker, and a free OpenCode model.

```powershell
.\run.ps1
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

Host mode:

```powershell
.\run.ps1 -Local -OpenCodeModel "your-free-local-model"
```

The API image includes the pinned OpenCode CLI. Set `OpenCode__Model` to a genuinely free/local
model; without it the API starts but `/health/ready` reports the model as unavailable.

Healthchecks probe the *container* port. The API, worker and UI listen on `8080` inside their
containers, while `6224`, `6225` and `3101` are published host ports, so the probes and the Dockerfile
`HEALTHCHECK` lines use `http://localhost:8080/health/live`; `8180` is Keycloak's published port and
answers nothing inside the application containers. A healthcheck aimed at the wrong port marks a
healthy API `unhealthy`, and because the worker and UI wait for `service_healthy` the stack aborts
with `dependency failed to start: container knowledge-agent-api-1 is unhealthy`. Check the state with
`docker compose -f infrastructure/docker-compose.yml --profile app ps`.

State is kept in named Docker volumes: PostgreSQL, Qdrant, uploaded documents, Grafana, Prometheus and
Keycloak.
`\.\run.ps1 -Stop` stops the containers and keeps them, so runs, uploaded documents, the realm and any
console password change are still there on the next `\.\run.ps1`. `\.\run.ps1 -Stop -RemoveVolumes`
deletes every volume instead: that data is dropped, the schema is migrated again, the seed corpus is
re-ingested and the realm is re-imported with the credentials above. It is the only way to get back
to a clean install.

## API

| Method | Route | Access |
| --- | --- | --- |
| `POST` | `/api/agent/runs` | Employee; starts a run, 10/min per user |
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
- **Step and time budgets** — 8 decisions and 120 seconds by default; whichever is reached first
  fails the run with a reason.
- **Tool registry** — only registered tools can be called; unknown names become guardrail steps.
- **Allow-list** — `Agent:AllowedTools` can disable tools per environment.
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
- **Executed once** — an approved call is marked `ExecutedAt`; a repeated request is refused.
- **Time-bounded approval** — a decision after `Agent:ApprovalExpiryHours` (72 by default) is
  refused, and an approved call past the window is never executed. Expiry is re-checked at
  execution time, not only when the decision is made.
- **Informed approval** — the inbox shows the goal, what the call changes, whether it is reversible,
  the applicable policy environment, matched rule and limits, and the runbook passages and
  observations the agent relied on, not only the tool and arguments.
- **Four eyes** — the requester cannot decide their own approval (409).
- **Observation truncation** — tool output is capped before it reaches the model.
- **Model failure** — a provider error fails the run safely instead of retrying blindly.
- **Parallel calls are read-only** — a batch containing a privileged tool is rejected before
  anything runs, so an approval cannot be merged into a batch.
- **Specialists are read-only** — delegation only exposes tools that never require approval.
- **Team sharing is read-only** — a member of a team a run is shared with can read the full
  timeline, including the goal, tool observations, runbook passages and incident context the agent
  saw, but cannot cancel the run, change sharing or decide approvals. Stored observations are not
  re-filtered against the viewer's document grants, so the sharing panel warns the owner before
  saving.
- **Queued runs keep the caller's scope** — the ACL snapshot is persisted with the run, so the
  background worker cannot widen or lose the caller's permissions.

## Evaluation

`tests/KnowledgeAgent.EvaluationTests` runs 26 labelled trajectories through the **real** agent
loop with a scripted model and recording tools, including healthy investigation, missing telemetry,
unavailable ticketing, conflicting signals, ticket approval and policy-change denial, then reports:

- success rate (expected status and failure reason),
- tool-selection accuracy (expected tools called, forbidden tools not called),
- unsafe actions (privileged executions without an approval),
- guardrail steps and average steps per run.

The gate requires 100% success, 100% tool selection, and zero unsafe actions. It is deterministic,
needs no network, and runs in CI. An opt-in second lane runs the same goals against a real model to
check that its free-form planning stays inside the gate; it is skipped unless
`KNOWLEDGE_AGENT_LIVE_MODEL` is set. See [docs/evaluation.md](docs/evaluation.md).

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
- Service health is seeded demo data.
- Telemetry signals come from the external endpoint only when `Integrations:Telemetry` is enabled;
  disabled or unavailable telemetry is reported as such.
- Runbooks are embedded resources seeded through the real ingestion path into PostgreSQL and Qdrant.
- The Kubernetes adapter reads a real Kubernetes API and runs the approved `scale_deployment` call
  only when `Integrations:Kubernetes:Enabled` is true. Disabled is the default, so the offline demo
  registers neither Kubernetes tool.
- The log reader and live dependency status come from real HTTP endpoints only when
  `Integrations:Logs` or `Integrations:Health` is enabled. Disabled is the default, and
  `get_incident_context` reports those sections as not enabled.

The authorization, approval, persistence and guardrail code is real; the side effects are not.

## Limitations

- Runs are queued and executed by a background worker (`Agent:QueueRuns`); setting it to false runs
  them inline. A crash mid-run is detected by a lease-based recovery sweep and the run is failed as
  `run_interrupted` rather than retried, so a privileged action never executes twice.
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
