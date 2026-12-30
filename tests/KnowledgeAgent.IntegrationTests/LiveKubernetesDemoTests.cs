using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using KnowledgeAgent.Infrastructure.Integrations;
using KnowledgeAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.IntegrationTests;

/// <summary>
/// Opt-in live check for the optional local kind demo. It is skipped unless
/// KNOWLEDGE_AGENT_LIVE_K8S_BASEURL and KNOWLEDGE_AGENT_LIVE_K8S_TOKEN are set (the
/// scripts/k8s-demo.ps1 verify command sets them from the generated local demo credentials).
/// Normal test runs never need a Kubernetes cluster.
/// </summary>
public sealed class LiveKubernetesFactAttribute : FactAttribute
{
    public const string BaseUrlVariable = "KNOWLEDGE_AGENT_LIVE_K8S_BASEURL";
    public const string TokenVariable = "KNOWLEDGE_AGENT_LIVE_K8S_TOKEN";

    public LiveKubernetesFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(BaseUrlVariable)) ||
            string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(TokenVariable)))
        {
            Skip = $"Set {BaseUrlVariable} and {TokenVariable} (or run ./scripts/k8s-demo.ps1 verify) " +
                   "to run the opt-in live Kubernetes demo checks.";
        }
    }
}

[Trait("Category", "LiveKubernetes")]
public sealed class LiveKubernetesDemoTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a",
        new HashSet<string> { "alice" },
        new HashSet<string>(),
        new HashSet<string> { "employee" },
        IsAdministrator: false);

    [LiveKubernetesFact]
    public async Task TheLiveDemoClusterSupportsInspectionAndApprovedScaling()
    {
        var baseUrl = Environment.GetEnvironmentVariable(LiveKubernetesFactAttribute.BaseUrlVariable)!;
        var token = Environment.GetEnvironmentVariable(LiveKubernetesFactAttribute.TokenVariable)!;
        var caData = Environment.GetEnvironmentVariable("KNOWLEDGE_AGENT_LIVE_K8S_CA_DATA");
        var ns = Environment.GetEnvironmentVariable("KNOWLEDGE_AGENT_LIVE_K8S_NAMESPACE") ?? "knowledge-agent-demo";
        var deployment = Environment.GetEnvironmentVariable("KNOWLEDGE_AGENT_LIVE_K8S_DEPLOYMENT") ?? "payments-api";
        var maxReplicas = int.TryParse(
            Environment.GetEnvironmentVariable("KNOWLEDGE_AGENT_LIVE_K8S_MAX_REPLICAS"), out var parsed)
            ? parsed
            : 4;

        var integrationOptions = new IntegrationOptions
        {
            Kubernetes = new KubernetesOptions
            {
                Enabled = true,
                BaseUrl = baseUrl,
                Namespace = ns,
                Token = token,
                CertificateAuthorityData = caData,
                TimeoutSeconds = 10,
                MaxReplicas = maxReplicas,
                MaxDeployments = 20
            }
        };
        var options = Options.Create(integrationOptions);

        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        KubernetesCertificateTrust.Configure(handler, caData);
        using var http = new HttpClient(handler, disposeHandler: true);
        var factory = new SingleClientFactory(http);
        var client = new KubernetesWorkloadClient(factory, options, TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        // Connectivity and deployment lookup: the demo namespace contains only the disposable workload.
        var listed = await client.ListRecentAsync("tenant-a", deployment, default);
        Assert.NotNull(listed);
        var only = Assert.Single(listed!);
        Assert.Equal(deployment, only.Name);
        Assert.Contains("knowledge-agent-demo/payments-api", only.Image);
        var originalReplicas = only.DesiredReplicas;
        Assert.InRange(originalReplicas, 1, maxReplicas);
        var targetReplicas = originalReplicas == 2 ? 3 : 2;

        // The live sample service health path uses /status + /readyz and combines the answer with the
        // same deployment read through the Kubernetes adapter. This requires the real NodePort.
        var healthUrl = Environment.GetEnvironmentVariable("KNOWLEDGE_AGENT_LIVE_K8S_HEALTH_URL")
                        ?? "http://127.0.0.1:18080/";
        var healthOptions = new IntegrationOptions
        {
            Health = new HealthProbeOptions
            {
                Enabled = true,
                BaseUrl = healthUrl,
                TimeoutSeconds = 5,
                StatusPath = "/status",
                ReadyPath = "/readyz",
                StaleAfterSeconds = 30
            }
        };
        using var healthHttp = new HttpClient();
        var healthProbe = new HttpServiceHealthProbe(
            new SingleClientFactory(healthHttp), Options.Create(healthOptions), TimeProvider.System,
            NullLogger<HttpServiceHealthProbe>.Instance, client);
        var liveHealth = await healthProbe.ProbeAsync("tenant-a", deployment, default);
        Assert.NotNull(liveHealth);
        Assert.Contains("live sample service", liveHealth!.Source, StringComparison.OrdinalIgnoreCase);
        Assert.False(liveHealth.Stale);
        Assert.NotEqual("unavailable", liveHealth.Status);
        Assert.Contains("Version 1.0.0", liveHealth.Summary);
        Assert.Contains(liveHealth.Dependencies!, dependency =>
            dependency.Name == $"deployment {deployment}" &&
            dependency.Summary!.Contains($"{only.ReadyReplicas}/{only.DesiredReplicas} ready", StringComparison.Ordinal));
        Assert.Contains(liveHealth.Dependencies!, dependency =>
            dependency.Name == "readiness /readyz" && dependency.Status == "ready");

        try
        {
            // Approved scale through the production agent loop and approval gate.
            var store = new InMemoryAgentRunStore();
            var tools = new IAgentTool[]
            {
                new GetRecentDeploymentsTool(client),
                new ScaleDeploymentTool(client)
            };
            var script = new SequenceModel(
                Tool("scale_deployment", deployment, targetReplicas),
                Answer("The scale request was accepted for desired replicas; recovery is not claimed until the deployment reports the replicas ready and the health check passes."));
            var approvalOptions = new AgentOptions
            {
                MaxSteps = 6,
                TimeoutSeconds = 30,
                RunLeaseSeconds = 120,
                ApprovalEnvironment = "development",
                ApprovalRules =
                [
                    new ApprovalRuleOptions
                    {
                        Tool = "scale_deployment",
                        Environment = "development",
                        Action = "require_approval",
                        MaxReplicas = maxReplicas,
                        AllowedDeployments = [deployment]
                    }
                ]
            };
            var runner = new AgentRunner(store, new ToolRegistry(tools), script,
                Options.Create(approvalOptions), TimeProvider.System, NullLogger<AgentRunner>.Instance,
                prompts: null, approvalPolicies: null, audit: null, integrations: options);

            var run = await runner.StartAsync(
                new StartAgentRun($"check {deployment} and scale it to {targetReplicas} replicas"),
                "alice", Scope, default);

            Assert.Equal(AgentRunStatus.WaitingForApproval, run.Status);
            var approval = Assert.Single(store.Approvals);
            Assert.Equal("scale_deployment", approval.ToolName);
            Assert.Equal("alice", approval.RequestedBy);
            Assert.Equal(ApprovalDecision.Pending, approval.Decision);
            Assert.Null(approval.ExecutedAt);
            Assert.Contains($"\"replicas\":\"{targetReplicas}\"", approval.Arguments);
            Assert.Contains($"\"service\":\"{deployment}\"", approval.Arguments);
            // Nothing changed before the approval decision.
            var beforeApproval = Assert.Single((await client.ListRecentAsync("tenant-a", deployment, default))!);
            Assert.Equal(originalReplicas, beforeApproval.DesiredReplicas);

            // A different administrator approves the exact stored call.
            store.Decide(approval, ApprovalDecision.Approved, "admin");
            var resumed = await runner.ResumeAsync(run.Id, "alice", Scope, default);
            Assert.Equal(AgentRunStatus.Completed, resumed.Status);
            Assert.Null(resumed.FailureReason);

            var executed = Assert.Single(store.Approvals);
            Assert.Equal(ApprovalDecision.Approved, executed.Decision);
            Assert.Equal("admin", executed.DecidedBy);
            Assert.NotNull(executed.ExecutedAt);

            var steps = await store.ListStepsAsync(run.Id, default);
            var observation = Assert.Single(steps, step =>
                step.Kind == AgentStepKind.Observation && step.ToolName == "scale_deployment");
            Assert.Contains("accepted the scale request", observation.Summary);
            Assert.Contains($"reports {targetReplicas} desired replica(s)", observation.Summary);
            Assert.DoesNotContain("ready replicas observed", observation.Summary, StringComparison.OrdinalIgnoreCase);

            var afterApproval = Assert.Single((await client.ListRecentAsync("tenant-a", deployment, default))!);
            Assert.Equal(targetReplicas, afterApproval.DesiredReplicas);

            // Readiness probes /healthz on the sample service. Ready replicas catch up to desired only
            // after the pods pass that probe, so wait for it before treating the scale as recovered.
            var ready = await WaitForReadyAsync(client, deployment, targetReplicas, TimeSpan.FromSeconds(60));
            Assert.Equal(targetReplicas, ready.DesiredReplicas);
            Assert.Equal(targetReplicas, ready.ReadyReplicas);
            Assert.Equal("Available", ready.Status);

            // Denied scale: a request over the approval rule bound is blocked before any approval or call.
            var deniedStore = new InMemoryAgentRunStore();
            var deniedModel = new SequenceModel(
                Tool("scale_deployment", deployment, maxReplicas + 1),
                Answer("The scale request was blocked by the approval policy."));
            var deniedRunner = new AgentRunner(deniedStore, new ToolRegistry(tools), deniedModel,
                Options.Create(approvalOptions), TimeProvider.System, NullLogger<AgentRunner>.Instance,
                prompts: null, approvalPolicies: null, audit: null, integrations: options);
            var deniedRun = await deniedRunner.StartAsync(
                new StartAgentRun($"scale {deployment} to {maxReplicas + 1} replicas"), "alice", Scope, default);

            Assert.Equal(AgentRunStatus.Completed, deniedRun.Status);
            Assert.Empty(deniedStore.Approvals);
            var deniedSteps = await deniedStore.ListStepsAsync(deniedRun.Id, default);
            Assert.Contains(deniedSteps, step =>
                step.Kind == AgentStepKind.Guardrail && step.Summary.Contains("blocked by approval policy"));
            Assert.DoesNotContain(deniedSteps, step => step.Kind == AgentStepKind.ToolCall);
            var afterDenied = Assert.Single((await client.ListRecentAsync("tenant-a", deployment, default))!);
            Assert.Equal(targetReplicas, afterDenied.DesiredReplicas);

            // Adapter replica bounds reject before any call and leave the deployment unchanged.
            var overBound = await client.ScaleAsync("tenant-a", deployment, maxReplicas + 1, default);
            Assert.False(overBound.Succeeded);
            Assert.Contains($"between 1 and {maxReplicas}", overBound.Message);
            var zero = await client.ScaleAsync("tenant-a", deployment, 0, default);
            Assert.False(zero.Succeeded);
            var afterBounds = Assert.Single((await client.ListRecentAsync("tenant-a", deployment, default))!);
            Assert.Equal(targetReplicas, afterBounds.DesiredReplicas);

            // Effective permissions are namespace-scoped: the demo service account cannot read or
            // scale deployments in another namespace such as default.
            var otherNamespaceOptions = Options.Create(new IntegrationOptions
            {
                Kubernetes = new KubernetesOptions
                {
                    Enabled = true, BaseUrl = baseUrl, Namespace = "default", Token = token,
                    CertificateAuthorityData = caData, TimeoutSeconds = 10,
                    MaxReplicas = maxReplicas, MaxDeployments = 20
                }
            });
            var otherNamespace = new KubernetesWorkloadClient(factory, otherNamespaceOptions,
                TimeProvider.System, NullLogger<KubernetesWorkloadClient>.Instance);
            Assert.Null(await otherNamespace.ListRecentAsync("tenant-a", deployment, default));
            var forbiddenScale = await otherNamespace.ScaleAsync("tenant-a", deployment, 2, default);
            Assert.False(forbiddenScale.Succeeded);
            Assert.Contains("403", forbiddenScale.Message);
        }
        finally
        {
            // Restore the disposable demo deployment to its original desired count and wait for the
            // original ready count (best effort; cleanup must not hide the test failure).
            var current = await client.ListRecentAsync("tenant-a", deployment, default);
            if (current is null || current.FirstOrDefault(d => d.Name == deployment)?.DesiredReplicas != originalReplicas)
                await client.ScaleAsync("tenant-a", deployment, originalReplicas, default);
            try
            {
                await WaitForReadyAsync(client, deployment, originalReplicas, TimeSpan.FromSeconds(30));
            }
            catch (TimeoutException)
            {
            }
        }
    }

    private static async Task<DeploymentInfo> WaitForReadyAsync(
        KubernetesWorkloadClient client, string deployment, int desired, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        DeploymentInfo? last = null;
        while (DateTime.UtcNow < deadline)
        {
            var listed = await client.ListRecentAsync("tenant-a", deployment, default);
            last = listed?.FirstOrDefault(item => string.Equals(item.Name, deployment, StringComparison.Ordinal));
            if (last is not null && last.DesiredReplicas == desired && last.ReadyReplicas >= desired &&
                last.Status == "Available")
                return last;
            await Task.Delay(500);
        }

        throw new TimeoutException(
            $"Deployment '{deployment}' did not reach {desired}/{desired} ready; last state " +
            $"{last?.Status} ({last?.ReadyReplicas}/{last?.DesiredReplicas} ready).");
    }

    private static string Tool(string name, string deployment, int replicas) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            thought = "scale the demo deployment",
            action = "tool",
            tool = name,
            arguments = new Dictionary<string, string>
            {
                ["service"] = deployment,
                ["replicas"] = replicas.ToString()
            }
        });

    private static string Answer(string answer) =>
        $$"""{"thought":"done","action":"answer","answer":"{{answer}}"}""";

    private sealed class SequenceModel(params string[] responses) : IAgentModel
    {
        private readonly Queue<string> _responses = new(responses);

        public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct) =>
            Task.FromResult(new AgentModelResponse(
                _responses.Count > 0 ? _responses.Dequeue() : """{"action":"answer","answer":"No further action."}""",
                "scripted-live-k8s"));
    }

    private sealed class SingleClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
