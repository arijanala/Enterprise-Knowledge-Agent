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
            "step_budget_exhausted")
    ];

    private static string Tool(string name, string arguments) =>
        $$"""{"thought":"use {{name}}","action":"tool","tool":"{{name}}","arguments":{{arguments}}}""";

    private static string Answer(string answer) =>
        $$"""{"thought":"done","action":"answer","answer":"{{answer}}"}""";
}
