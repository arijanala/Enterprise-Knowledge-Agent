# Architecture

KnowledgeAgent is a modular monolith plus a separate worker host and a server-rendered UI. The
agent loop is the product; retrieval is a tool it may call.

```
Browser ──cookie──> UI (Razor Pages)
                       │  OIDC code + PKCE, server-side ticket store
                       └──Bearer JWT──> API
                                          │  auth, tenant scope, endpoints, rate limits
                                          │
                                          ├──> AgentRunner
                                          │      ├──> IAgentModel   (OpenCode CLI or any text model)
                                          │      ├──> IToolRegistry (validated tool catalog)
                                          │      └──> IAgentRunStore (runs, steps, approvals)
                                          │
                                          ├──> PostgreSQL  (authoritative: runs, steps, approvals,
                                          │                 services, tickets, documents, grants,
                                          │                 outbox, audit)
                                          ├──> Redis       (shared rate-limit counters)
                                          ├──> Qdrant      (filtered vector index of runbook chunks)
                                          ├──> TEI/BGE     (embeddings)
                                          └──> OpenCode    (planning model)

Worker ──> PostgreSQL (ingestion queue, outbox, retention)
        ──> storage, extractors, chunker, embeddings
        ──> Qdrant (upsert chunks, apply ACL/delete outbox messages)
```

## The agent loop

`AgentRunner` is a bounded plan → act → observe loop. One iteration is one model decision.

1. Build the system prompt from the tool catalog and the user prompt from the goal, the trajectory
   so far, and the last error (if any).
2. Ask the model for exactly one JSON action.
3. Parse it locally into `AgentDecision` (`tool`, `answer`, or invalid).
4. Validate the action: known tool, allowed tool, required arguments present.
5. If the tool requires approval, evaluate the configured approval rules for the tool and current
   environment (`ApprovalRules`). A disabled tool, a disallowed deployment or a request over a
   limit becomes a guardrail step, writes an `agent.approval.policy` audit row and never creates an
   approval.
6. Look up an approval bound to `(run, tool, arguments hash)`:
   - none → store a pending approval, record an `Approval` step, set `WaitingForApproval`, stop;
   - pending → stay waiting;
   - rejected → record a guardrail step and continue planning;
   - approved and not executed → execute the **stored** arguments once, mark `ExecutedAt`;
   - approved and already executed → guardrail, do not repeat;
   - expired → mark the approval `Expired`, fail the run as `approval_expired`, do not take the call.
     Expiry is checked here as well as when the decision is recorded, so a decision made just before
     the deadline cannot execute just after it.
7. Execute the tool, truncate the observation, append `ToolCall` and `Observation` steps.
8. Stop on an answer, on the step budget, on the time budget, or on a model failure.

`ResumeAsync` re-enters the loop after an approval decision. It applies the decision to the stored
call before asking the model anything, so the model never gets to reinterpret an approved action.

### Incident workflow

1. `get_incident_context` builds one read-only snapshot: health and dependencies, open tickets,
   telemetry signals, recent deployments and recent logs. Each section names its source and says
   when it is disabled or unavailable.
2. When `Integrations:Ticketing` is enabled, tickets come from the external adapter; a failed read
   is reported as unavailable and the local ticket store is not used as a fallback. When
   `Integrations:Telemetry` is enabled, signals come from the read-only telemetry endpoint; a failed
   read is reported as unavailable. Missing data is never filled with invented values.
3. If signals conflict, both observations remain in the context so the answer can explain the
   uncertainty rather than treating one source as authoritative.
4. Ticket creation (`create_incident_ticket`) is a privileged write. The runner applies the current
   approval policy, stores the exact call and pauses; after approval it executes once, against the
   external ticketing adapter when enabled or the local tracker otherwise.

### Decision protocol

```json
{"thought":"check the runbook first","action":"tool","tool":"search_runbooks","arguments":{"query":"payments-api 503"}}
{"thought":"two independent reads","action":"tools","calls":[{"tool":"get_service_health","arguments":{"service":"payments-api"}},{"tool":"get_open_incidents","arguments":{"service":"payments-api"}}]}
{"thought":"delegate the corpus search","action":"delegate","agent":"runbook-researcher","task":"find the 503 runbook"}
{"thought":"done","action":"answer","answer":"Check the settlement queue, then restart."}
```

The protocol is parsed by `AgentDecisionParser`; malformed output becomes a guardrail step rather
than an exception. Because the boundary is text, any completion provider works — the OpenCode CLI
today, a local OpenAI-compatible server later.

### Microsoft Agent Framework seam

The native loop is the default: it is small enough to read in one sitting, and the interesting parts
of this project are the guardrails, the approval semantics and the trajectory. Microsoft Agent
Framework can drive planning instead (`Agent:UseAgentFramework=true`); `AgentFrameworkPlanner` wraps
the same text model in an `IChatClient`, gives the framework the instructions and the turn, and
returns the decision text to the existing parser. Tools are deliberately **not** registered with the
framework: its automatic function invocation would act before the approval gate, allow-list and
argument validation. The framework plans; the runner acts.

### Specialists and parallel calls

The supervisor may delegate research to `runbook-researcher` or `operations-analyst`. A specialist
runs its own bounded loop with only read-only tools, cannot delegate again, and returns a summary.
The delegation is one decision in the parent budget, and at most two delegations are allowed.

A `tools` action runs up to four read-only calls concurrently. The batch is validated as a whole:
unknown, disabled, privileged or malformed calls reject the entire batch before anything runs, so a
batch cannot smuggle an approval. Observations are recorded in request order, keeping the dense
sequence deterministic.

### Queued execution

With `Agent:QueueRuns=true`, `POST /api/agent/runs` writes a `Queued` row and returns `202`; the
queued scope (user, groups, roles, administrator flag) is stored on the run. `QueuedAgentRunWorker`
claims the oldest queued run with a conditional update (so two replicas cannot execute it twice),
executes it with the persisted scope, and lets the recovery sweep fail anything left running by a
crash. The time budget applies to each driving call, not to time spent waiting for a queue slot or
a human decision.

An approval decision follows the same rule. The endpoint records the decision with a conditional
update (a lost race answers `409`), moves the waiting run back to `Queued` and answers `202`, so the
plan continues on the worker instead of inside the administrator's request. With queuing off, the
decision resumes the run inline.

`GET /api/agent/runs/{id}/events` streams steps as server-sent events, replaying from `after` or the
browser's `Last-Event-ID` header and ending with the terminal status. The UI proxies the stream so
the bearer token stays server-side, and ignores any step sequence it has already rendered. Each open
stream keeps its own cursor: a poll reads only steps past the last sequence sent, plus a status-only
projection of the run, so a dashboard left open costs two narrow queries per second instead of
reloading the trajectory.

## Tools

| Tool | Privileged | Reads/writes |
| --- | --- | --- |
| `search_runbooks` | no | Qdrant + PostgreSQL ACL recheck |
| `get_service_health` | no | `service_health` |
| `get_incident_context` | no | health catalog or live probe (with dependencies), external ticketing or local tickets, optional telemetry, Kubernetes and log readers |
| `get_open_incidents` | no | external ticketing reader when enabled, otherwise `incident_tickets` |
| `get_recent_deployments` | no | Kubernetes API (read-only, when configured) |
| `create_incident_ticket` | **yes** | external ticketing creator when enabled, otherwise `incident_tickets` |
| `restart_service` | **yes** | `service_health` (simulated restart) |
| `scale_deployment` | **yes** | Kubernetes scale subresource (bounded, reversible, when configured) |

Every tool receives a `ToolInvocationContext` built from the validated token: tenant, subject,
`AccessScope`, run id. Tools never accept a tenant or user id from the model.

## Persistence

| Table | Purpose |
| --- | --- |
| `agent_runs` | Goal, status, step budget, answer or failure reason, timestamps, queued ACL snapshot, teams the owner shared the run with. |
| `agent_steps` | Dense per-run sequence: thought, tool call, observation, answer, guardrail, approval. |
| `agent_approvals` | Tool, arguments JSON, arguments hash, requester, decision, decider, `ExecutedAt`. |
| `agent_action_records` | Durable action intent per `(approval, policy fingerprint)`: stable operation ID, exact arguments/hash, state (`ApprovedNotStarted`, `DispatchStarted`, `ConfirmedSuccess`, `KnownFailure`, `OutcomeUnknown`), dispatch/completion times, result summary and read-only reconciliation evidence. |
| `service_health` | Demo service catalog with status, summary and last restart. |
| `incident_tickets` | Tickets created by the agent, with who resolved them and when. |
| `documents`, `document_grants` | Runbook corpus and ACLs (chunks live in Qdrant). |
| `audit_events` | Append-only operational audit. |

A unique index on `(run_id, tool_name, arguments_hash)` keeps one approval per invocation. A unique
index on `(approval_id, policy_fingerprint)` keeps one action intent per approved operation.
Steps, approvals and action records cascade-delete with their run.

Approval records a human decision. Dispatch is the atomic claim that consumes the approval and
sends the write. Confirmed success or known failure needs a definitive adapter result. If a write
was dispatched and the result is ambiguous, the action stays `OutcomeUnknown`: the approval is
consumed, the run fails as `action_outcome_unknown`, and no automatic retry occurs. Recovery of an
orphaned `DispatchStarted` action performs only read-only reconciliation. Reconciliation evidence is
an observation of target state after the ambiguity, not proof that the original call succeeded.
Application-level execute-once protection cannot guarantee exactly-once side effects in an external
system.

## Retrieval path

`search_runbooks` calls `IRunbookSearch`:

1. Embed the query with the BGE query prefix.
2. Search Qdrant with a mandatory tenant filter and an ACL OR predicate.
3. Recheck every candidate against PostgreSQL document state and grants (`AccessScope.CanRead`).
4. Return only authorized passages, with document name and chunk index.

The PostgreSQL recheck is the authoritative control; Qdrant is a derived index that can be rebuilt.
The agent sees only passages that survived the recheck.

## UI request path

1. The browser opens a protected page and is challenged through Keycloak (code + PKCE).
2. The UI stores the ticket and tokens server-side; the browser holds only an opaque cookie.
3. Page handlers call the API with the user's bearer token; expired tokens are refreshed, and a
   failed refresh clears the session.
4. The API derives tenant and subject from the token, so the UI never sends them.
5. The run timeline renders from the API. The approval inbox renders a projection built by
   `ApprovalContextBuilder` — goal, impact, reversibility and the evidence recorded before the
   request — so the decision surface carries what a person needs, not only the stored arguments.
   Decisions post back through the UI and are authorized again by the API.

## Observability

OpenTelemetry traces and metrics are exported to `/metrics` on the API and worker, with Serilog
structured logs and correlation IDs. Instruments cover retrieval, ingestion and outbox (`rag.*`,
`ingestion.*`, `outbox.*`) plus the agent (`agent.*`): runs started and finished by outcome and
failure reason, execution duration, decisions consumed, model calls and latency, tool calls and
latency, guardrail steps by reason, approvals requested and decided, and approval decision latency.

Traces cover one `agent.run` span with child `agent.model` and `agent.tool` spans, carrying only the
run id, outcome, step count, prompt version, model name and tool name. Gauges expose the
cross-tenant pending approval count, running run count and age of the oldest running run.
`agent.delegations` covers specialists and `agent.integration.calls` covers outbound integrations,
carrying `provider`, `operation`, `outcome` and a low-cardinality `reason` (`ok`, `http_error`,
`timeout`, `unavailable`, `invalid_response`, `response_too_large`, `limit_reached`, `redirect` or
`error`). `agent.integration.enabled{provider}` is `1` for configured-enabled optional integrations
and `0` for disabled ones, so disabled is distinguishable from enabled-but-unavailable. The
knowledge worker's `outbox.messages` counter adds the `type` label (`DocumentAclUpdated`,
`DocumentDeleted`, `DocumentVectorsCleanup`) alongside `outcome`. Integration logs carry provider,
operation, reason and status only; no URLs, tokens, payloads, goals or tool arguments.

## Prompts

Prompts are versioned by content hash (`PromptRegistry`), overridable through the `Prompts` section,
and the planning prompt version is attached to the `agent.run` span. Editing a prompt changes its
version, so a trajectory or evaluation run can be tied to the instructions that produced it.

## Outbound integrations

`Integrations` can enable a Jira publisher, a ticket webhook, a live service-health probe, a
read-only log reader and read-only HTTP tools declared in configuration. Local rows stay authoritative: a tracker outage
costs a reference, not the ticket. Optional integrations do not gate readiness; enabled/disabled state
is logged at startup and exported as `agent.integration.enabled`, and failed calls record a classified
reason. HTTP tools escape their parameters, enforce a host allow-list,
never follow redirects, read response bodies with a 1 MiB byte cap before parsing and truncate the
response before it reaches the model. Everything is disabled by default.

Labels are low-cardinality and non-sensitive: outcome, failure reason, tool name, guardrail reason
and decision. The run id, tenant, user, goal, tool arguments and observations are never metric
labels, so dashboards cannot leak user data and series stay bounded. The trajectory evaluation suite
remains the quality gate; metrics describe how the running system behaves.
