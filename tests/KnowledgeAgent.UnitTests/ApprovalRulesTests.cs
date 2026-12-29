using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// Approval rules are server-side policy, evaluated from configuration and stored arguments. These
/// tests pin the default policy, environment matching, scale limits, disabled tools, fail-closed
/// configuration, audit output, and policy changes between request and execution.
/// </summary>
public sealed class ApprovalRulesTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    private static readonly ToolDescriptor Restart = new(
        "restart_service", "Restart a service.", [new ToolParameter("service", "string", "service")], true);

    private static readonly ToolDescriptor Scale = new(
        "scale_deployment", "Scale a deployment.",
        [new ToolParameter("service", "string", "service"), new ToolParameter("replicas", "string", "replicas")],
        true);

    private static readonly ToolDescriptor Search = new(
        "search_runbooks", "Search runbooks.", [new ToolParameter("query", "string", "query")], false);

    [Fact]
    public void TicketCreationIsPrivilegedByDefaultAndCanBeDisabledByRule()
    {
        var ticket = new ToolDescriptor(
            "create_incident_ticket", "Create a ticket.",
            [new ToolParameter("service", "string", "service"), new ToolParameter("summary", "string", "summary")],
            true);
        var arguments = new Dictionary<string, string>
        {
            ["service"] = "payments-api", ["summary"] = "Elevated 503 rate"
        };
        var defaultOptions = new AgentOptions { ApprovalEnvironment = "development" };
        var allowed = ApprovalRules.Evaluate(defaultOptions, new IntegrationOptions(), ticket, arguments);
        Assert.True(allowed.Allowed);
        Assert.True(allowed.RequiresApproval);
        Assert.Equal("default", allowed.Rule);

        var disabledOptions = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "create_incident_ticket", Environment = "production", Action = "disable"
                }
            ]
        };
        var disabled = ApprovalRules.Evaluate(disabledOptions, new IntegrationOptions(), ticket, arguments);
        Assert.False(disabled.Allowed);
        Assert.Contains("disabled by approval policy", disabled.Reason);
    }

    [Fact]
    public void DefaultPolicyRequiresApprovalWithNoExtraLimits()
    {
        var options = new AgentOptions { ApprovalEnvironment = "development" };
        var integrations = new IntegrationOptions();

        var restart = ApprovalRules.Evaluate(options, integrations, Restart,
            new Dictionary<string, string> { ["service"] = "payments-api" });
        var search = ApprovalRules.Evaluate(options, integrations, Search,
            new Dictionary<string, string> { ["query"] = "payments" });

        Assert.True(restart.Allowed);
        Assert.True(restart.RequiresApproval);
        Assert.Equal("default", restart.Rule);
        Assert.Equal("development", restart.Environment);
        Assert.Contains("Default policy", restart.Summary);
        Assert.Contains("no extra limits", restart.Summary);

        Assert.True(search.Allowed);
        Assert.False(search.RequiresApproval);
        Assert.Empty(ApprovalRules.Validate(options, integrations));
    }

    [Fact]
    public void FirstRuleMatchingToolAndEnvironmentApplies()
    {
        var options = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment", Environment = "staging", Action = "require_approval",
                    MaxReplicas = 8, AllowedDeployments = ["payments-api"]
                },
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment", Environment = "production", Action = "require_approval",
                    MaxReplicas = 4, AllowedDeployments = ["payments-api"]
                }
            ]
        };
        var integrations = new IntegrationOptions { Kubernetes = new KubernetesOptions { Enabled = true, MaxReplicas = 10 } };

        var staging = ApprovalRules.Evaluate(
            WithEnvironment(options, "staging"),
            integrations,
            Scale,
            Arguments("payments-api", "6"));
        var production = ApprovalRules.Evaluate(options, integrations, Scale, Arguments("payments-api", "5"));

        Assert.Equal("ApprovalRules[0]", staging.Rule);
        Assert.True(staging.Allowed);
        Assert.Contains("replicas 6 <= 8", staging.Summary);

        Assert.Equal("ApprovalRules[1]", production.Rule);
        Assert.Equal("production", production.Environment);
        Assert.False(production.Allowed);
        Assert.Contains("exceeds the maximum of 4", production.Reason);
        Assert.Empty(ApprovalRules.Validate(options, integrations));
    }

    [Fact]
    public async Task ScaleRuleEnforcesReplicasAllowListAndScaleUpDelta()
    {
        var options = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment", Environment = "production", Action = "require_approval",
                    MaxReplicas = 6, MaxScaleUpDelta = 2,
                    AllowedDeployments = ["payments-api", "search-api"]
                }
            ]
        };
        var integrations = new IntegrationOptions { Kubernetes = new KubernetesOptions { Enabled = true, MaxReplicas = 10 } };
        var evaluator = new ApprovalPolicyEvaluator(
            Options.Create(options), Options.Create(integrations), new StubDeployments("payments-api", 2));

        var allowed = await evaluator.EvaluateAsync("tenant-a", Scale, Arguments("payments-api", "4"), default);
        Assert.True(allowed.Allowed);
        Assert.Equal("ApprovalRules[0]", allowed.Rule);
        Assert.Contains("replicas 4 <= 6", allowed.Summary);
        Assert.Contains("scale-up delta 2 <= 2", allowed.Summary);
        Assert.Contains("deployment payments-api is in the allow-list", allowed.Summary);

        var tooLarge = await evaluator.EvaluateAsync("tenant-a", Scale, Arguments("payments-api", "5"), default);
        Assert.False(tooLarge.Allowed);
        Assert.Contains("scale-up of 3", tooLarge.Reason);
        Assert.Contains("limit is 2", tooLarge.Reason);

        var scaleDown = await evaluator.EvaluateAsync("tenant-a", Scale, Arguments("payments-api", "1"), default);
        Assert.True(scaleDown.Allowed);
        Assert.Contains("no scale-up", scaleDown.Summary);

        var notAllowed = await evaluator.EvaluateAsync("tenant-a", Scale, Arguments("other-api", "3"), default);
        Assert.False(notAllowed.Allowed);
        Assert.Contains("not in the allowed deployment list", notAllowed.Reason);

        var unknown = new ApprovalPolicyEvaluator(
            Options.Create(options), Options.Create(integrations), new StubDeployments());
        var noCurrent = await unknown.EvaluateAsync("tenant-a", Scale, Arguments("payments-api", "4"), default);
        Assert.False(noCurrent.Allowed);
        Assert.Contains("current replica count", noCurrent.Reason);
        Assert.Contains("unavailable", noCurrent.Summary);
    }

    [Fact]
    public async Task DisabledToolIsBlockedBeforeApprovalNeverReachesTheToolAndIsAudited()
    {
        var settings = new AgentOptions
        {
            MaxSteps = 4, TimeoutSeconds = 30,
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "restart_service", Environment = "production", Action = "disable"
                }
            ]
        };
        var store = new InMemoryAgentRunStore();
        var tool = RestartTool();
        var audit = new RecordingAuditLog();
        var runner = CreateRunner(store, tool, settings, audit,
            Tool("restart_service", """{"service":"payments-api"}"""),
            Answer("The restart is blocked by policy."));

        var run = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(0, tool.Calls);
        Assert.Empty(store.Approvals);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
                                       step.Summary.Contains("blocked by approval policy"));
        var entry = Assert.Single(audit.Entries, item => item.Action == "agent.approval.policy");
        Assert.Equal("alice", entry.ActorId);
        Assert.Equal(run.Id.ToString(), entry.ResourceId);
        Assert.Contains("tool=restart_service", entry.Detail);
        Assert.Contains("environment=production", entry.Detail);
        Assert.Contains("rule=ApprovalRules[0]", entry.Detail);
        Assert.Contains("decision=denied", entry.Detail);
        Assert.DoesNotContain("token", entry.Detail, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payments-api", entry.Detail);
    }

    [Fact]
    public async Task ScaleRequestRejectedByPolicyNeverReachesTheIntegration()
    {
        var settings = new AgentOptions
        {
            MaxSteps = 4, TimeoutSeconds = 30,
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment", Environment = "production", Action = "require_approval",
                    MaxReplicas = 4
                }
            ]
        };
        var store = new InMemoryAgentRunStore();
        var tool = ScaleTool();
        var audit = new RecordingAuditLog();
        var runner = CreateRunner(store, tool, settings, audit,
            Tool("scale_deployment", """{"service":"payments-api","replicas":"5"}"""),
            Answer("The scale request exceeds the policy limit."));

        var run = await runner.StartAsync(new StartAgentRun("scale payments-api to five replicas"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Completed, run.Status);
        Assert.Equal(0, tool.Calls);
        Assert.Empty(store.Approvals);
        var steps = await store.ListStepsAsync(run.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
                                       step.Summary.Contains("exceeds the maximum of 4"));
        Assert.Contains(audit.Entries, item => item.Action == "agent.approval.policy" &&
                                               item.Detail!.Contains("decision=denied"));
    }

    [Fact]
    public void InvalidOrMissingPolicyConfigurationFailsClosed()
    {
        var emptyEnvironment = new AgentOptions { ApprovalEnvironment = "" };
        var integrations = new IntegrationOptions();
        Assert.Contains(ApprovalRules.Validate(emptyEnvironment, integrations),
            error => error.Contains("ApprovalEnvironment"));
        Assert.False(ApprovalRules.Evaluate(emptyEnvironment, integrations, Restart,
            new Dictionary<string, string> { ["service"] = "payments-api" }).Allowed);

        var unknownAction = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules = [new ApprovalRuleOptions { Tool = "restart_service", Environment = "production", Action = "allow" }]
        };
        Assert.Contains(ApprovalRules.Validate(unknownAction, integrations),
            error => error.Contains("Action must be"));
        var invalid = ApprovalRules.Evaluate(unknownAction, integrations, Restart,
            new Dictionary<string, string> { ["service"] = "payments-api" });
        Assert.False(invalid.Allowed);
        Assert.Equal("invalid_config", invalid.Rule);
        Assert.Contains("invalid", invalid.Reason, StringComparison.OrdinalIgnoreCase);

        var limitsOnRestart = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "restart_service", Environment = "production", MaxReplicas = 3
                }
            ]
        };
        Assert.Contains(ApprovalRules.Validate(limitsOnRestart, integrations),
            error => error.Contains("scale limits are only valid"));

        var kubernetes = new IntegrationOptions { Kubernetes = new KubernetesOptions { Enabled = true, MaxReplicas = 10 } };
        var missingScaleRule = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules = [new ApprovalRuleOptions { Tool = "restart_service", Environment = "production" }]
        };
        Assert.Contains(ApprovalRules.Validate(missingScaleRule, kubernetes),
            error => error.Contains("no approval rule covers 'scale_deployment'"));

        var widening = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment", Environment = "production", MaxReplicas = 12
                }
            ]
        };
        Assert.Contains(ApprovalRules.Validate(widening, kubernetes),
            error => error.Contains("cannot exceed Integrations:Kubernetes:MaxReplicas"));

        var valid = new AgentOptions
        {
            ApprovalEnvironment = "production",
            ApprovalRules =
            [
                new ApprovalRuleOptions
                {
                    Tool = "scale_deployment", Environment = "production", MaxReplicas = 6,
                    MaxScaleUpDelta = 2, AllowedDeployments = ["payments-api"]
                }
            ]
        };
        Assert.Empty(ApprovalRules.Validate(valid, kubernetes));
    }

    [Fact]
    public async Task PolicyChangeBetweenRequestAndApprovalInvalidatesTheDecision()
    {
        var firstSettings = ScaleSettings(maxReplicas: 5);
        var store = new InMemoryAgentRunStore();
        var tool = ScaleTool();
        var audit = new RecordingAuditLog();
        var scaleCall = Tool("scale_deployment", """{"service":"payments-api","replicas":"4"}""");

        var firstRunner = CreateRunner(store, tool, firstSettings, audit, scaleCall, Answer("Done."));
        var waiting = await firstRunner.StartAsync(new StartAgentRun("scale payments-api to four replicas"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        var approved = Assert.Single(store.Approvals);
        store.Decide(approved, ApprovalDecision.Approved, "admin");

        // A changed limit for the same tool and environment changes the fingerprint. The approval
        // grant is no longer valid and must be given again under the new policy.
        var changedRunner = CreateRunner(store, tool, ScaleSettings(maxReplicas: 6), audit, scaleCall, Answer("Done."));
        var resumed = await changedRunner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.WaitingForApproval, resumed.Status);
        Assert.Equal(0, tool.Calls);
        var reset = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Pending, reset.Decision);
        Assert.Null(reset.DecidedBy);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Approval &&
                                       step.Summary.Contains("approve it again") &&
                                       step.Summary.Contains("ApprovalRules[0]"));
    }

    [Fact]
    public async Task StricterPolicyChangeBeforeExecutionDeniesTheApprovedCall()
    {
        var store = new InMemoryAgentRunStore();
        var tool = ScaleTool();
        var audit = new RecordingAuditLog();
        var scaleCall = Tool("scale_deployment", """{"service":"payments-api","replicas":"4"}""");
        var firstRunner = CreateRunner(store, tool, ScaleSettings(maxReplicas: 5), audit,
            scaleCall, Answer("Done."));

        var waiting = await firstRunner.StartAsync(new StartAgentRun("scale payments-api to four replicas"), "alice", Scope, default);
        Assert.Equal(AgentRunStatus.WaitingForApproval, waiting.Status);
        store.Decide(Assert.Single(store.Approvals), ApprovalDecision.Approved, "admin");

        // The limit dropped to 3 after the person approved 4 replicas. The approved call must not
        // reach the tool, and the run stops with a visible policy denial.
        var strictRunner = CreateRunner(store, tool, ScaleSettings(maxReplicas: 3), audit, scaleCall, Answer("Done."));
        var resumed = await strictRunner.ResumeAsync(waiting.Id, "alice", Scope, default);

        Assert.Equal(AgentRunStatus.Failed, resumed.Status);
        Assert.Equal(ApprovalPolicy.DeniedFailureReason, resumed.FailureReason);
        Assert.Equal(0, tool.Calls);
        var stored = Assert.Single(store.Approvals);
        Assert.Equal(ApprovalDecision.Denied, stored.Decision);
        Assert.Equal("policy", stored.DecidedBy);
        Assert.Null(stored.ExecutedAt);
        var steps = await store.ListStepsAsync(waiting.Id, default);
        Assert.Contains(steps, step => step.Kind == AgentStepKind.Guardrail &&
                                       step.Summary.Contains("does not allow this call"));
        Assert.Contains(audit.Entries, item => item.Action == "agent.approval.policy" &&
                                               item.ActorId == "system" &&
                                               item.Detail!.Contains("decision=denied") &&
                                               item.Detail.Contains("phase=execution"));
    }

    private static AgentOptions ScaleSettings(int maxReplicas) => new()
    {
        MaxSteps = 4, TimeoutSeconds = 30,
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

    private static AgentOptions WithEnvironment(AgentOptions options, string environment) =>
        new()
        {
            ApprovalEnvironment = environment,
            ApprovalRules = options.ApprovalRules,
            AllowedTools = options.AllowedTools
        };

    private static StubTool RestartTool() =>
        new("restart_service", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);

    private static StubTool ScaleTool() =>
        new("scale_deployment", requiresApproval: true,
            parameters:
            [
                new ToolParameter("service", "string", "service"),
                new ToolParameter("replicas", "string", "replicas")
            ]);

    private static AgentRunner CreateRunner(
        IAgentRunStore store, IAgentTool tool, AgentOptions settings, IAuditLog audit,
        params string[] responses) =>
        new(store, new ToolRegistry([tool]), new ScriptedAgentModel(responses),
            Options.Create(settings), new FixedTimeProvider(DateTimeOffset.UtcNow),
            NullLogger<AgentRunner>.Instance, prompts: null, approvalPolicies: null, audit: audit);

    private static Dictionary<string, string> Arguments(string service, string replicas) =>
        new() { ["service"] = service, ["replicas"] = replicas };

    private static string Tool(string name, string arguments) =>
        $$"""{"thought":"act","action":"tool","tool":"{{name}}","arguments":{{arguments}}}""";

    private static string Answer(string answer) =>
        JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private sealed class StubDeployments(string? name = null, int replicas = 0) : IDeploymentReader
    {
        public bool Enabled => true;

        public Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(
            string tenantId, string? service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeploymentInfo>?>(
                name is null || (service is not null && !string.Equals(service, name, StringComparison.OrdinalIgnoreCase))
                    ? []
                    : [new DeploymentInfo(name, "payments:1.0", replicas, replicas, "Available", DateTimeOffset.UtcNow)]);
    }

    private sealed class RecordingAuditLog : IAuditLog
    {
        public List<AuditEntry> Entries { get; } = [];

        public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
            string? resourceId, string? detail, string? correlationId, CancellationToken ct)
        {
            Entries.Add(new AuditEntry(Guid.NewGuid(), actorId, action, resourceType, resourceId, detail,
                correlationId, DateTimeOffset.UtcNow));
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<AuditEntry>>(Entries.Take(take).ToArray());

        public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) => Task.CompletedTask;
    }
}
