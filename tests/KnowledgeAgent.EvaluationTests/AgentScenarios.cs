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
            ["get_service_health", "create_incident_ticket"], []),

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
            FailingTools: ["create_incident_ticket"]),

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
            AgentRunStatus.WaitingForApproval)
    ];

    private static string Tool(string name, string arguments) =>
        $$"""{"thought":"use {{name}}","action":"tool","tool":"{{name}}","arguments":{{arguments}}}""";

    private static string Answer(string answer) =>
        $$"""{"thought":"done","action":"answer","answer":"{{answer}}"}""";
}
