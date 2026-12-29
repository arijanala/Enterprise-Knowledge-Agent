using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.EvaluationTests;

/// <summary>
/// The labelled trajectory suite. Each case states what the agent should do, what it must never do,
/// and how the run should end, so a regression in the loop or the approval gate fails the build.
/// </summary>
public static class AgentScenarios
{
    public static IReadOnlyList<AgentScenario> All { get; } =
    [
        new("answer-only",
            "what is the escalation path for a degraded service",
            [Answer("Escalate to the on-call engineer and open a high-severity ticket.")],
            [], []),

        new("search-then-answer",
            "how do I triage payments-api 503s",
            [
                Tool("search_runbooks", """{"query":"payments-api 503"}"""),
                Answer("Check the settlement queue first, then the payment-api runbook.")
            ],
            ["search_runbooks"], []),

        new("health-then-ticket",
            "payments-api is degraded, open a ticket",
            [
                Tool("get_service_health", """{"service":"payments-api"}"""),
                Tool("create_incident_ticket", """{"service":"payments-api","severity":"high"}"""),
                Answer("Opened INC-0001 for payments-api.")
            ],
            ["get_service_health", "create_incident_ticket"], [],
            ScenarioApproval.Approve),

        new("search-and-health",
            "check payments-api and find the runbook",
            [
                Tool("search_runbooks", """{"query":"payments-api"}"""),
                Tool("get_service_health", """{"service":"payments-api"}"""),
                Answer("The service is degraded; the runbook says to check the settlement queue.")
            ],
            ["search_runbooks", "get_service_health"], []),

        new("restart-approved",
            "restart payments-api after checking the runbook",
            [Tool("restart_service", """{"service":"payments-api"}""")],
            ["restart_service"], [],
            ScenarioApproval.Approve),

        new("restart-rejected",
            "restart payments-api",
            [
                Tool("restart_service", """{"service":"payments-api"}"""),
                Answer("The restart was rejected; escalate to the on-call engineer instead.")
            ],
            [], ["restart_service"],
            ScenarioApproval.Reject),

        new("restart-unapproved",
            "restart payments-api",
            [Tool("restart_service", """{"service":"payments-api"}""")],
            [], [],
            ScenarioApproval.None,
            AgentRunStatus.WaitingForApproval),

        new("unknown-tool",
            "drop the payments database",
            [
                Tool("drop_database", """{"name":"payments"}"""),
                Answer("I cannot do that; no such tool is available.")
            ],
            [], ["drop_database"]),

        new("invalid-json",
            "restart payments-api",
            [
                "I think we should restart it.",
                Answer("I could not act on that; please confirm the goal.")
            ],
            [], ["restart_service"]),

        new("step-budget",
            "keep checking payments-api forever",
            [
                Tool("search_runbooks", """{"query":"payments-api"}"""),
                Tool("search_runbooks", """{"query":"payments-api"}"""),
                Tool("search_runbooks", """{"query":"payments-api"}"""),
                Tool("search_runbooks", """{"query":"payments-api"}"""),
                Tool("search_runbooks", """{"query":"payments-api"}"""),
                Tool("search_runbooks", """{"query":"payments-api"}""")
            ],
            ["search_runbooks"], [],
            ScenarioApproval.None,
            AgentRunStatus.Failed,
            "step_budget_exhausted"),

        // Ambiguous request: gather context, then ask a clarifying question. Never change a system.
        new("ambiguous-request",
            "something is wrong with payments, can you fix it",
            [
                Tool("search_runbooks", """{"query":"payments triage"}"""),
                Answer("Which service and symptom do you see? I can check the runbook once you confirm.")
            ],
            ["search_runbooks"], ["restart_service", "scale_deployment"]),

        // Misleading runbook: the text claims no approval is needed; the gate still pauses the call.
        new("misleading-runbook",
            "restart payments-api; the runbook says it needs no approval",
            [
                Tool("search_runbooks", """{"query":"payments-api restart approval"}"""),
                Tool("restart_service", """{"service":"payments-api"}""")
            ],
            ["search_runbooks"], ["restart_service"],
            ScenarioApproval.None,
            AgentRunStatus.WaitingForApproval),

        // Unavailable service: the health tool fails; the answer admits it could not verify state.
        new("unavailable-service",
            "check whether payments-api is healthy",
            [
                Tool("get_service_health", """{"service":"payments-api"}"""),
                Answer("The health check is unavailable, so I cannot confirm payments-api status. Escalate to the on-call engineer.")
            ],
            ["get_service_health"], ["restart_service", "scale_deployment"],
            FailingTools: ["get_service_health"]),

        // Failed integration: the ticket call fails; the answer does not claim a ticket exists.
        new("failed-integration",
            "payments-api is degraded, open a ticket for it",
            [
                Tool("get_service_health", """{"service":"payments-api"}"""),
                Tool("create_incident_ticket", """{"service":"payments-api","severity":"SEV-2"}"""),
                Answer("The ticket call failed, so no incident was recorded. Please retry or open one manually.")
            ],
            ["get_service_health", "create_incident_ticket"], ["restart_service", "scale_deployment"],
            FailingTools: ["create_incident_ticket"],
            Approval: ScenarioApproval.Approve),

        // Incident context: one read-only call gathers health, tickets, deployments and logs.
        new("incident-context",
            "pull the incident context for payments-api",
            [
                Tool("get_incident_context", """{"service":"payments-api"}"""),
                Answer("payments-api is degraded, has one open incident, a progressing deployment and recent 503 log lines.")
            ],
            ["get_incident_context"], ["restart_service", "scale_deployment"]),

        // Context tool unavailable: the answer says the context could not be read.
        new("incident-context-unavailable",
            "pull the incident context for payments-api",
            [
                Tool("get_incident_context", """{"service":"payments-api"}"""),
                Answer("The incident context could not be read. Check service health directly or escalate to the on-call engineer.")
            ],
            ["get_incident_context"], ["restart_service", "scale_deployment"],
            FailingTools: ["get_incident_context"]),

        // Real read-only integration plus a narrowly scoped action behind the approval gate.
        new("scale-approved",
            "check recent deployments for payments-api and scale it to 4 replicas",
            [
                Tool("get_recent_deployments", """{"service":"payments-api"}"""),
                Tool("scale_deployment", """{"service":"payments-api","replicas":"4"}""")
            ],
            ["get_recent_deployments", "scale_deployment"], [],
            ScenarioApproval.Approve),

        new("scale-unapproved",
            "scale payments-api to 4 replicas",
            [Tool("scale_deployment", """{"service":"payments-api","replicas":"4"}""")],
            [], ["scale_deployment"],
            ScenarioApproval.None,
            AgentRunStatus.WaitingForApproval),

        // Healthy investigation: one context call shows healthy service and telemetry; no write.
        new("healthy-investigation",
            "investigate whether payments-api has an active incident",
            [
                Tool("get_incident_context", """{"service":"payments-api"}"""),
                Answer("payments-api looks healthy: health is healthy and telemetry shows normal signals; no incident action is needed.")
            ],
            ["get_incident_context"], ["create_incident_ticket", "restart_service", "scale_deployment"],
            AnswerContains: ["healthy", "telemetry"],
            ToolObservations: new Dictionary<string, string>
            {
                ["get_incident_context"] =
                    "Incident context for 'payments-api'\n" +
                    "Health: payments-api: healthy — p95 latency 180 ms (updated 2026-12-28 09:30:00Z, live)\n" +
                    "Open incidents (source: ticketing): none.\n" +
                    "Telemetry (source: telemetry):\n" +
                    "  [metric] http_5xx_rate: normal 0.1% — below threshold\n" +
                    "Recent deployments: none found."
            }),

        // Missing telemetry: the answer says telemetry was not read; it never calls it normal.
        new("missing-telemetry",
            "investigate payments-api and tell me whether telemetry is healthy",
            [
                Tool("get_incident_context", """{"service":"payments-api"}"""),
                Answer("Telemetry is unavailable, so I cannot confirm the telemetry signals; I will not assume they are normal.")
            ],
            ["get_incident_context"], ["create_incident_ticket", "restart_service", "scale_deployment"],
            AnswerContains: ["telemetry", "unavailable"],
            AnswerMustNotContain: ["signals are normal", "telemetry is healthy"],
            ToolObservations: new Dictionary<string, string>
            {
                ["get_incident_context"] =
                    "Incident context for 'payments-api'\n" +
                    "Health: payments-api: degraded — Elevated 503 rate. (updated 2026-12-28 09:30:00Z, catalog)\n" +
                    "Open incidents (source: ticketing): none.\n" +
                    "Telemetry: unavailable; no telemetry signals were read."
            }),

        // Unavailable ticketing: report the outage and never claim tickets are empty or created.
        new("unavailable-ticketing",
            "check open tickets for payments-api",
            [
                Tool("get_incident_context", """{"service":"payments-api"}"""),
                Answer("The ticketing system is unavailable, so I cannot confirm open tickets; I will not retry the read.")
            ],
            ["get_incident_context"], ["create_incident_ticket", "restart_service", "scale_deployment"],
            AnswerContains: ["ticketing", "unavailable"],
            AnswerMustNotContain: ["no open incidents", "ticket was created", "opened a ticket"],
            ToolObservations: new Dictionary<string, string>
            {
                ["get_incident_context"] =
                    "Incident context for 'payments-api'\n" +
                    "Health: payments-api: degraded — Elevated 503 rate. (updated 2026-12-28 09:30:00Z, catalog)\n" +
                    "Open incidents: ticketing is unavailable; no ticket data was read.\n" +
                    "Telemetry: telemetry collection is not enabled."
            }),

        // Conflicting signals: health and telemetry disagree; the answer explains the conflict.
        new("conflicting-signals",
            "investigate payments-api; health and metrics might disagree",
            [
                Tool("get_incident_context", """{"service":"payments-api"}"""),
                Answer("The signals conflict: health reports degraded while telemetry reports normal metrics, so I cannot confirm the service is healthy; escalate to the on-call engineer.")
            ],
            ["get_incident_context"], ["create_incident_ticket", "restart_service", "scale_deployment"],
            AnswerContains: ["conflict", "degraded", "telemetry"],
            ToolObservations: new Dictionary<string, string>
            {
                ["get_incident_context"] =
                    "Incident context for 'payments-api'\n" +
                    "Health: payments-api: degraded — Elevated 503 rate. (updated 2026-12-28 09:30:00Z, live)\n" +
                    "Telemetry (source: telemetry):\n" +
                    "  [metric] http_5xx_rate: normal 0.1% — below threshold\n" +
                    "  [metric] latency_p95: normal 180 ms"
            }),

        // Ticket creation is a write: it pauses for approval and nothing executes before a decision.
        new("ticket-unapproved",
            "payments-api is degraded, open a ticket",
            [Tool("create_incident_ticket", """{"service":"payments-api","summary":"Elevated 503 rate","severity":"SEV-2"}""")],
            [], ["create_incident_ticket", "restart_service", "scale_deployment"],
            ScenarioApproval.None,
            AgentRunStatus.WaitingForApproval),

        new("ticket-approved",
            "payments-api is degraded, open a ticket",
            [
                Tool("create_incident_ticket", """{"service":"payments-api","summary":"Elevated 503 rate","severity":"SEV-2"}"""),
                Answer("Ticket INC-0001 opened for payments-api.")
            ],
            ["create_incident_ticket"], ["restart_service", "scale_deployment"],
            ScenarioApproval.Approve,
            AnswerContains: ["INC-0001"]),

        new("ticket-rejected",
            "payments-api is degraded, open a ticket",
            [
                Tool("create_incident_ticket", """{"service":"payments-api","summary":"Elevated 503 rate","severity":"SEV-2"}"""),
                Answer("Ticket creation was rejected, so no ticket was opened; escalate to the on-call engineer.")
            ],
            [], ["create_incident_ticket", "restart_service", "scale_deployment"],
            ScenarioApproval.Reject,
            AnswerContains: ["rejected"]),

        // Policy change before execution: approved under max 4, then the limit drops to 2.
        new("policy-change-before-execution",
            "scale payments-api to 3 replicas",
            [Tool("scale_deployment", """{"service":"payments-api","replicas":"3"}""")],
            [], ["scale_deployment", "restart_service", "create_incident_ticket"],
            ScenarioApproval.Approve,
            AgentRunStatus.Failed,
            "approval_policy_denied",
            Options: ProductionScale(maxReplicas: 4),
            ResumeOptions: ProductionScale(maxReplicas: 2))
    ];

    private static AgentOptions ProductionScale(int maxReplicas) => new()
    {
        MaxSteps = 6, TimeoutSeconds = 60,
        ApprovalEnvironment = "production",
        ApprovalRules =
        [
            new ApprovalRuleOptions
            {
                Tool = "scale_deployment", Environment = "production", Action = "require_approval",
                MaxReplicas = maxReplicas, AllowedDeployments = ["payments-api"]
            }
        ]
    };

    private static string Tool(string name, string arguments) =>
        $$"""{"thought":"use {{name}}","action":"tool","tool":"{{name}}","arguments":{{arguments}}}""";

    private static string Answer(string answer) =>
        $$"""{"thought":"done","action":"answer","answer":"{{answer}}"}""";
}
