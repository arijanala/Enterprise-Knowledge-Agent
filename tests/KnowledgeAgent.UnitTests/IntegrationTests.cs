using System.Net;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using KnowledgeAgent.Infrastructure.Integrations;
using KnowledgeAgent.Infrastructure.Tools;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class IntegrationTests
{
    private static readonly ToolInvocationContext Context = new(
        "tenant-a", "alice",
        new AccessScope("tenant-a", new HashSet<string> { "alice" }, new HashSet<string>(), new HashSet<string>(), false),
        Guid.NewGuid());

    [Fact]
    public async Task JiraPublisherPostsAnIssueAndReturnsItsKey()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, """{"key":"OPS-42"}"""));
        var publisher = JiraPublisher(handler);

        var result = await publisher.PublishAsync(Ticket(), default);

        Assert.True(result.Succeeded);
        Assert.Equal("OPS-42", result.Reference);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("https://example.atlassian.net/rest/api/2/issue", request.Uri.ToString());
        Assert.Equal("Basic", request.Authorization!.Scheme);
        var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("OPS", body.RootElement.GetProperty("fields").GetProperty("project").GetProperty("key").GetString());
    }

    [Fact]
    public async Task JiraPublisherRejectsASuccessStatusWithoutANonEmptyStringKey()
    {
        foreach (var body in new[]
                 {
                     "{}",
                     """{"key":""}""",
                     """{"key":null}""",
                     """{"key":42}""",
                     """{"key":{"value":"OPS-42"}}""",
                     "[]"
                 })
        {
            var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, body));
            var result = await JiraPublisher(handler).PublishAsync(Ticket(), default);

            Assert.False(result.Succeeded, body);
            Assert.Null(result.Reference);
            Assert.Equal(IntegrationReasons.InvalidResponse, result.Reason);
            Assert.Single(handler.Requests);
        }
    }

    [Fact]
    public async Task TicketToolDoesNotReportJiraSyncedWhenJiraReturnsInvalidResponse()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.Created, "{}"));
        var tool = new CreateIncidentTicketTool(new StubTicketStore(),
            new StubTicketCreator(false), [JiraPublisher(handler)], TimeProvider.System);
        var outcomes = new List<(string Provider, string Outcome, string Reason)>();
        using var listener = new System.Diagnostics.Metrics.MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Meter == KnowledgeAgent.Application.Agent.AgentTelemetry.Meter &&
                instrument.Name == "agent.integration.calls")
                current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            string? provider = null, outcome = null, reason = null;
            foreach (var tag in tags)
            {
                if (tag.Key == "provider") provider = tag.Value?.ToString();
                else if (tag.Key == "outcome") outcome = tag.Value?.ToString();
                else if (tag.Key == "reason") reason = tag.Value?.ToString();
            }
            if (provider == "jira")
                lock (outcomes) outcomes.Add((provider, outcome ?? "", reason ?? ""));
        });
        listener.Start();

        var result = await tool.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["summary"] = "503s for a subset of merchants",
            ["severity"] = "SEV-2"
        }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("Opened INC-1", result.Observation);
        Assert.DoesNotContain("synced to jira", result.Observation);
        Assert.Contains("jira sync failed", result.Observation);
        Assert.Contains(outcomes, entry =>
            entry.Outcome == "failed" && entry.Reason == IntegrationReasons.InvalidResponse);
        Assert.DoesNotContain(outcomes, entry => entry.Outcome == "succeeded");
    }

    [Fact]
    public async Task WebhookPublisherPostsTheTicketEvent()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.Accepted));
        var publisher = new WebhookTicketPublisher(new StubFactory(handler),
            Options.Create(Settings(webhook: new TicketWebhookOptions { Enabled = true, Url = "https://hooks.example.com/t", Token = "abc" })),
            NullLogger<WebhookTicketPublisher>.Instance);

        var result = await publisher.PublishAsync(Ticket(), default);

        Assert.True(result.Succeeded);
        var request = Assert.Single(handler.Requests);
        Assert.Equal("Bearer", request.Authorization!.Scheme);
        var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("INC-1", body.RootElement.GetProperty("reference").GetString());
    }

    [Fact]
    public async Task ExternalToolSubstitutesParametersAndRejectsAHostOutsideTheAllowList()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"status":"degraded"}""")
        });
        var tool = new ConfigurableHttpTool(StatusTool("status.example.com"),
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);

        var result = await tool.InvokeAsync(new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("degraded", result.Observation);
        Assert.Equal("https://status.example.com/api/payments-api", Assert.Single(handler.Requests).Uri.ToString());

        var denied = new ConfigurableHttpTool(StatusTool("other.example.com"),
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);
        var deniedResult = await denied.InvokeAsync(new Dictionary<string, string> { ["service"] = "x" }, Context, default);
        Assert.False(deniedResult.Succeeded);
        Assert.Contains("allow-list", deniedResult.Observation);

        var noHosts = new ExternalToolOptions
        {
            Name = "status_lookup",
            Description = "Reads an external status page.",
            UrlTemplate = "https://status.example.com/api/{service}",
            Parameters = ["service"],
            AllowedHosts = []
        };
        var unconfigured = new ConfigurableHttpTool(noHosts,
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);
        var unconfiguredResult = await unconfigured.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.False(unconfiguredResult.Succeeded);
        Assert.Contains("allowed", unconfiguredResult.Observation, StringComparison.OrdinalIgnoreCase);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public void ExternalToolConfigurationRequiresANonEmptyAllowList()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrations:ExternalTools:0:Name"] = "status_lookup",
                ["Integrations:ExternalTools:0:Description"] = "Reads an external status page.",
                ["Integrations:ExternalTools:0:UrlTemplate"] = "https://status.example.com/api/{service}",
                ["Integrations:ExternalTools:0:Parameters:0"] = "service"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddKnowledgeInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<IntegrationOptions>>().Value);
        Assert.Contains("allowed host", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task KubernetesReaderListsDeploymentsAndFiltersToTheService()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, KubernetesDeploymentList()));
        var reader = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var listed = await reader.ListRecentAsync("tenant-a", "payments-api", default);

        var deployment = Assert.Single(listed!);
        Assert.Equal("payments-api", deployment.Name);
        Assert.Equal("registry.example.com/payments-api:1.4.2", deployment.Image);
        Assert.Equal(3, deployment.DesiredReplicas);
        Assert.Equal(2, deployment.ReadyReplicas);
        Assert.Equal("Progressing", deployment.Status);
        Assert.Equal(DateTimeOffset.Parse("2026-12-28T09:00:00Z"), deployment.UpdatedAt);

        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://k8s.example.com/apis/apps/v1/namespaces/ops/deployments", request.Uri.ToString());
        Assert.Equal("Bearer", request.Authorization!.Scheme);
        Assert.Equal("k8s-token", request.Authorization.Parameter);
    }

    [Fact]
    public async Task KubernetesScalerPatchesTheScaleSubresourceAndEnforcesTheReplicaBound()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"kind":"Scale","spec":{"replicas":4}}"""));
        var scaler = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var result = await scaler.ScaleAsync("tenant-a", "payments-api", 4, default);

        Assert.True(result.Succeeded);
        Assert.Contains("accepted the scale request", result.Message);
        Assert.Contains("reports 4 desired replica(s)", result.Message);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Patch, request.Method);
        Assert.Equal("https://k8s.example.com/apis/apps/v1/namespaces/ops/deployments/payments-api/scale",
            request.Uri.ToString());
        Assert.Equal("application/merge-patch+json", request.ContentType);
        var body = JsonDocument.Parse(request.Body!);
        Assert.Equal(4, body.RootElement.GetProperty("spec").GetProperty("replicas").GetInt32());

        Assert.False((await scaler.ScaleAsync("tenant-a", "payments-api", 0, default)).Succeeded);
        Assert.False((await scaler.ScaleAsync("tenant-a", "payments-api", 11, default)).Succeeded);
        Assert.False((await scaler.ScaleAsync("tenant-a", "payments/../x", 2, default)).Succeeded);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task KubernetesScaleReportsAcceptedRequestAndTheReturnedCountSeparately()
    {
        var mismatched = new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"kind":"Scale","spec":{"replicas":2}}"""));
        var scaler = new KubernetesWorkloadClient(new StubFactory(mismatched),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var result = await scaler.ScaleAsync("tenant-a", "payments-api", 4, default);

        Assert.True(result.Succeeded);
        Assert.Contains("accepted the scale request for 4 replica(s)", result.Message);
        Assert.Contains("reports 2 desired replica(s)", result.Message);

        var oversized = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(new string('a', IntegrationLimits.MaxResponseBytes + 1))
        });
        var unverified = new KubernetesWorkloadClient(new StubFactory(oversized),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var unverifiedResult = await unverified.ScaleAsync("tenant-a", "payments-api", 3, default);

        Assert.True(unverifiedResult.Succeeded);
        Assert.Contains("accepted the scale request", unverifiedResult.Message);
        Assert.Contains("not verified", unverifiedResult.Message);
        Assert.DoesNotContain("reports", unverifiedResult.Message);
    }

    [Fact]
    public async Task KubernetesUnavailableClusterAndForbiddenNamespaceFailClosed()
    {
        var unavailable = new RecordingHandler(_ => throw new HttpRequestException("connection refused"));
        var unavailableClient = new KubernetesWorkloadClient(new StubFactory(unavailable),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        Assert.Null(await unavailableClient.ListRecentAsync("tenant-a", "payments-api", default));
        var unavailableScale = await unavailableClient.ScaleAsync("tenant-a", "payments-api", 2, default);
        Assert.False(unavailableScale.Succeeded);
        Assert.Contains("unavailable", unavailableScale.Message, StringComparison.OrdinalIgnoreCase);
        var unavailableTool = await new GetRecentDeploymentsTool(unavailableClient).InvokeAsync(
            new Dictionary<string, string>(), Context, default);
        Assert.False(unavailableTool.Succeeded);
        Assert.Contains("unavailable", unavailableTool.Observation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ready", unavailableTool.Observation, StringComparison.OrdinalIgnoreCase);

        var forbidden = new RecordingHandler(_ => Json(HttpStatusCode.Forbidden, "{}"));
        var forbiddenClient = new KubernetesWorkloadClient(new StubFactory(forbidden),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        Assert.Null(await forbiddenClient.ListRecentAsync("tenant-a", "payments-api", default));
        var forbiddenScale = await forbiddenClient.ScaleAsync("tenant-a", "payments-api", 2, default);
        Assert.False(forbiddenScale.Succeeded);
        Assert.Contains("403", forbiddenScale.Message);
        Assert.Equal(2, forbidden.Requests.Count);
    }

    [Fact]
    public void KubernetesCertificateAuthorityConfigurationIsValidated()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Integrations:Kubernetes:Enabled"] = "true",
                ["Integrations:Kubernetes:BaseUrl"] = "https://127.0.0.1:16443",
                ["Integrations:Kubernetes:Namespace"] = "knowledge-agent-demo",
                ["Integrations:Kubernetes:CertificateAuthorityData"] = "not-base64",
                ["Agent:ApprovalEnvironment"] = "development",
                ["Agent:ApprovalRules:0:Tool"] = "scale_deployment",
                ["Agent:ApprovalRules:0:Environment"] = "development",
                ["Agent:ApprovalRules:0:Action"] = "require_approval",
                ["Agent:ApprovalRules:0:MaxReplicas"] = "4"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKnowledgeInfrastructure(configuration);
        using var provider = services.BuildServiceProvider();

        var error = Assert.Throws<OptionsValidationException>(() =>
            provider.GetRequiredService<IOptions<IntegrationOptions>>().Value);
        Assert.Contains("certificate authority", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.True(KubernetesCertificateTrust.IsValid(null));
        Assert.True(KubernetesCertificateTrust.IsValid(""));
        Assert.False(KubernetesCertificateTrust.IsValid("not-base64"));
    }

    [Fact]
    public async Task KubernetesSetsAuthorizationOnEachRequestInsteadOfSharedDefaultHeaders()
    {
        var handler = new RecordingHandler(request => request.Method == HttpMethod.Get
            ? Json(HttpStatusCode.OK, KubernetesDeploymentList())
            : Json(HttpStatusCode.OK, """{"spec":{"replicas":2}}"""));
        var factory = new SharedHttpClientFactory(handler);
        var client = new KubernetesWorkloadClient(factory,
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        await client.ListRecentAsync("tenant-a", "payments-api", default);
        await client.ScaleAsync("tenant-a", "payments-api", 2, default);

        Assert.Equal(2, handler.Requests.Count);
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("Bearer", request.Authorization!.Scheme);
            Assert.Equal("k8s-token", request.Authorization.Parameter);
        });
        Assert.Null(factory.Client.DefaultRequestHeaders.Authorization);
    }

    [Fact]
    public async Task KubernetesIntegrationIsDisabledByDefaultAndFailsClosed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, KubernetesDeploymentList()));
        var reader = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings()), TimeProvider.System, NullLogger<KubernetesWorkloadClient>.Instance);

        Assert.False(reader.Enabled);
        Assert.Null(await reader.ListRecentAsync("tenant-a", "payments-api", default));
        Assert.False((await reader.ScaleAsync("tenant-a", "payments-api", 2, default)).Succeeded);

        var deployments = new GetRecentDeploymentsTool(reader);
        var listed = await deployments.InvokeAsync(new Dictionary<string, string>(), Context, default);
        Assert.False(listed.Succeeded);
        Assert.Contains("not enabled", listed.Observation);

        var scale = new ScaleDeploymentTool(reader);
        var scaled = await scale.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["replicas"] = "2"
        }, Context, default);
        Assert.False(scaled.Succeeded);
        Assert.Empty(handler.Requests);
        Assert.True(scale.Descriptor.RequiresApproval);
        Assert.True(scale.Descriptor.Reversible);
    }

    [Fact]
    public async Task KubernetesToolsFormatDeploymentsAndValidateScaleArguments()
    {
        var handler = new RecordingHandler(request =>
            request.Method == HttpMethod.Get
                ? Json(HttpStatusCode.OK, KubernetesDeploymentList())
                : Json(HttpStatusCode.OK, """{"spec":{"replicas":2}}"""));
        var client = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var deployments = await new GetRecentDeploymentsTool(client).InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.True(deployments.Succeeded);
        Assert.Contains("payments-api: Progressing (2/3 ready)", deployments.Observation);
        Assert.Contains("payments-api:1.4.2", deployments.Observation);

        var scale = new ScaleDeploymentTool(client);
        var invalid = await scale.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["replicas"] = "many"
        }, Context, default);
        Assert.False(invalid.Succeeded);
        Assert.Contains("whole number", invalid.Observation);
        Assert.Single(handler.Requests);

        var scaled = await scale.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["replicas"] = "2"
        }, Context, default);
        Assert.True(scaled.Succeeded);
        Assert.Equal(2, handler.Requests.Count);
    }

    [Fact]
    public async Task LogReaderReadsBoundedLinesAndFailsClosed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"lines":["a","b","c","d"]}"""));
        var reader = new HttpLogReader(new StubFactory(handler),
            Options.Create(Settings(logs: new LogsOptions
            {
                Enabled = true,
                BaseUrl = "https://logs.example.com/",
                TimeoutSeconds = 5,
                MaxLines = 3
            })), NullLogger<HttpLogReader>.Instance);

        var lines = await reader.ReadRecentAsync("tenant-a", "payments-api", default);

        Assert.NotNull(lines);
        Assert.Equal(["a", "b", "c"], lines);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://logs.example.com/payments-api", request.Uri.ToString());
        Assert.Null(request.Authorization);

        var disabled = new HttpLogReader(new StubFactory(handler),
            Options.Create(Settings()), NullLogger<HttpLogReader>.Instance);
        Assert.False(disabled.Enabled);
        Assert.Null(await disabled.ReadRecentAsync("tenant-a", "payments-api", default));
        Assert.Single(handler.Requests);

        var failing = new HttpLogReader(
            new StubFactory(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            Options.Create(Settings(logs: new LogsOptions { Enabled = true, BaseUrl = "https://logs.example.com/" })),
            NullLogger<HttpLogReader>.Instance);
        Assert.Null(await failing.ReadRecentAsync("tenant-a", "payments-api", default));

        var malformed = new HttpLogReader(
            new StubFactory(new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"other":[]}"""))),
            Options.Create(Settings(logs: new LogsOptions { Enabled = true, BaseUrl = "https://logs.example.com/" })),
            NullLogger<HttpLogReader>.Instance);
        Assert.Null(await malformed.ReadRecentAsync("tenant-a", "payments-api", default));
    }

    [Fact]
    public async Task HealthProbeReadsOptionalDependenciesIntoServiceHealth()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            """{"status":"degraded","summary":"503 rate elevated","dependencies":[{"name":"db","status":"healthy"},{"name":"cache","status":"degraded","summary":"high miss rate"}]}"""));
        var probe = new HttpServiceHealthProbe(new StubFactory(handler),
            Options.Create(Settings(health: new HealthProbeOptions
            {
                Enabled = true,
                BaseUrl = "https://health.example.com/",
                TimeoutSeconds = 5
            })),
            TimeProvider.System, NullLogger<HttpServiceHealthProbe>.Instance);

        var health = await probe.ProbeAsync("tenant-a", "payments-api", default);

        Assert.NotNull(health);
        Assert.NotNull(health!.Dependencies);
        Assert.Equal(2, health.Dependencies!.Count);
        Assert.Equal(new ServiceDependency("db", "healthy"), health.Dependencies[0]);
        Assert.Equal("high miss rate", health.Dependencies[1].Summary);

        var tool = new GetServiceHealthTool(new StubServiceStore(null), probe);
        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.True(result.Succeeded);
        Assert.Contains("dependencies: db healthy, cache degraded", result.Observation);
    }

    [Fact]
    public async Task IncidentContextToolCombinesHealthTicketsDeploymentsAndLogs()
    {
        var now = DateTimeOffset.Parse("2026-12-28T09:30:00Z");
        var health = new ServiceHealth("tenant-a", "payments-api", "degraded", "Elevated 503 rate.",
            now, now.AddMinutes(-5),
            [new ServiceDependency("db", "healthy"), new ServiceDependency("cache", "degraded", "high miss rate")]);
        var ticket = new IncidentTicket(Guid.NewGuid(), "tenant-a", "INC-0001", "payments-api", "SEV-2",
            "503s on checkout", "open", "alice", now);
        var tool = new GetIncidentContextTool(
            new StubServiceStore(health),
            new StubProbe(enabled: false),
            new StubTicketStore([ticket]),
            new StubTicketingReader(false),
            new StubTelemetry(false),
            new StubDeployments(true, [new DeploymentInfo("payments-api", "payments:1.4.2", 3, 2, "Progressing", now)]),
            new StubLogs(true, ["2026-12-28T09:20:00Z ERROR 503 checkout", "2026-12-28T09:19:00Z WARN retry"]));

        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.False(tool.Descriptor.RequiresApproval);
        Assert.Contains("Health: payments-api: degraded", result.Observation);
        Assert.Contains("Dependencies: db healthy, cache degraded (high miss rate)", result.Observation);
        Assert.Contains("INC-0001 [SEV-2] open: 503s on checkout", result.Observation);
        Assert.Contains("payments-api: Progressing (2/3 ready), image payments:1.4.2", result.Observation);
        Assert.Contains("ERROR 503 checkout", result.Observation);

        var offline = new GetIncidentContextTool(
            new StubServiceStore(health), new StubProbe(false), new StubTicketStore(),
            new StubTicketingReader(false), new StubTelemetry(false),
            new StubDeployments(false), new StubLogs(false));
        var offlineResult = await offline.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.True(offlineResult.Succeeded);
        Assert.Contains("Kubernetes lookup is not enabled", offlineResult.Observation);
        Assert.Contains("log collection is not enabled", offlineResult.Observation);
        Assert.Contains("Telemetry: telemetry collection is not enabled.", offlineResult.Observation);

        var unavailable = new GetIncidentContextTool(
            new StubServiceStore(health), new StubProbe(false), new StubTicketStore(),
            new StubTicketingReader(false), new StubTelemetry(false),
            new StubDeployments(true), new StubLogs(true));
        var unavailableResult = await unavailable.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.Contains("Recent deployments: unavailable.", unavailableResult.Observation);
        Assert.Contains("Recent logs: unavailable.", unavailableResult.Observation);

        var missing = await tool.InvokeAsync(new Dictionary<string, string>(), Context, default);
        Assert.False(missing.Succeeded);
    }

    [Fact]
    public async Task IncidentContextUsesExternalTicketingAndTelemetryAndNeverFallsBack()
    {
        var now = DateTimeOffset.Parse("2026-12-28T09:30:00Z");
        var health = new ServiceHealth("tenant-a", "payments-api", "degraded", "Elevated 503 rate.", now);
        var local = new IncidentTicket(Guid.NewGuid(), "tenant-a", "INC-LOCAL", "payments-api", "SEV-2",
            "local ticket must not appear", "open", "alice", now);
        var tool = new GetIncidentContextTool(
            new StubServiceStore(health),
            new StubProbe(enabled: false),
            new StubTicketStore([local]),
            new StubTicketingReader(true,
                [new TicketSummary("OPS-42", "payments-api", "SEV-2", "open", "Checkout 503s in tracker", now)]),
            new StubTelemetry(true,
                [new TelemetrySignal("alert", "HighErrorRate", "firing", "4.1%", "5xx above threshold", now)]),
            new StubDeployments(false), new StubLogs(false));

        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.True(result.Succeeded);
        Assert.Contains("Open incidents (source: ticketing", result.Observation);
        Assert.Contains("OPS-42 [SEV-2] open: Checkout 503s in tracker", result.Observation);
        Assert.DoesNotContain("INC-LOCAL", result.Observation);
        Assert.Contains("Telemetry (source: telemetry):", result.Observation);
        Assert.Contains("[alert] HighErrorRate: firing 4.1% — 5xx above threshold", result.Observation);

        // When the enabled ticketing and telemetry sources fail, report them unavailable rather than
        // showing local/seeded rows or claiming there are no tickets or signals.
        var unavailable = new GetIncidentContextTool(
            new StubServiceStore(health), new StubProbe(false), new StubTicketStore([local]),
            new StubTicketingReader(true), new StubTelemetry(true),
            new StubDeployments(false), new StubLogs(false));
        var unavailableResult = await unavailable.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.Contains("Open incidents: ticketing is unavailable", unavailableResult.Observation);
        Assert.Contains("Telemetry: unavailable", unavailableResult.Observation);
        Assert.DoesNotContain("INC-LOCAL", unavailableResult.Observation);
        Assert.DoesNotContain("Open incidents: none", unavailableResult.Observation);
    }

    [Fact]
    public async Task TicketToolMirrorsTheLocalTicketIntoTheTracker()
    {
        var published = new RecordingPublisher();
        var tool = new CreateIncidentTicketTool(new StubTicketStore(),
            new StubTicketCreator(false), [published], TimeProvider.System);

        var result = await tool.InvokeAsync(new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["summary"] = "503s for a subset of merchants",
            ["severity"] = "SEV-2"
        }, Context, default);

        Assert.True(result.Succeeded);
        Assert.True(tool.Descriptor.RequiresApproval);
        Assert.Contains("Opened INC-1", result.Observation);
        Assert.Contains("jira OPS-42", result.Observation);
        Assert.Single(published.Tickets);
    }

    [Fact]
    public async Task TicketToolCreatesInExternalTicketingWhenEnabledAndFailsClosed()
    {
        var store = new StubTicketStore();
        var creator = new StubTicketCreator(true, TicketCreateResult.Created("OPS-42"));
        var tool = new CreateIncidentTicketTool(store, creator, [], TimeProvider.System);
        var arguments = new Dictionary<string, string>
        {
            ["service"] = "payments-api",
            ["summary"] = "503s for a subset of merchants",
            ["severity"] = "SEV-2"
        };

        var created = await tool.InvokeAsync(arguments, Context, default);
        Assert.True(created.Succeeded);
        Assert.Contains("Created OPS-42", created.Observation);
        Assert.Equal(0, store.CreateCalls);
        Assert.Equal(1, creator.Calls);

        var failing = new CreateIncidentTicketTool(store,
            new StubTicketCreator(true, TicketCreateResult.Failed("Ticketing is unavailable; no ticket was created.")),
            [], TimeProvider.System);
        var failed = await failing.InvokeAsync(arguments, Context, default);
        Assert.False(failed.Succeeded);
        Assert.Contains("unavailable", failed.Observation);
        Assert.Equal(0, store.CreateCalls);
    }

    [Fact]
    public async Task TicketingAdapterReadsAndCreatesTicketsWithBoundsAndFailsClosed()
    {
        var handler = new RecordingHandler(request =>
            request.Method == HttpMethod.Get
                ? Json(HttpStatusCode.OK, """{"tickets":[{"reference":"OPS-42","service":"payments-api","severity":"SEV-2","status":"open","summary":"Checkout 503s","createdAt":"2026-12-28T09:00:00Z"},{"reference":"OPS-43","summary":"second"}]}""")
                : Json(HttpStatusCode.Created, """{"reference":"OPS-44"}"""));
        var client = new HttpTicketClient(new StubFactory(handler),
            Options.Create(Settings(ticketing: new TicketingOptions
            {
                Enabled = true, BaseUrl = "https://tickets.example.com/", Token = "ticket-token",
                TimeoutSeconds = 5, MaxTickets = 1
            })), NullLogger<HttpTicketClient>.Instance);

        var listed = await client.ListOpenAsync("tenant-a", "payments-api", default);
        var ticket = Assert.Single(listed!);
        Assert.Equal("OPS-42", ticket.Reference);
        Assert.Equal("Checkout 503s", ticket.Summary);
        var read = handler.Requests[0];
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.Equal("https://tickets.example.com/tickets?status=open&service=payments-api", read.Uri.ToString());
        Assert.Equal("Bearer", read.Authorization!.Scheme);
        Assert.Equal("ticket-token", read.Authorization.Parameter);

        var created = await client.CreateAsync("tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default);
        Assert.True(created.Succeeded);
        Assert.Equal("OPS-44", created.Reference);
        var post = handler.Requests[1];
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.Equal("https://tickets.example.com/tickets", post.Uri.ToString());
        var body = JsonDocument.Parse(post.Body!);
        Assert.Equal("payments-api", body.RootElement.GetProperty("service").GetString());
        Assert.Equal("alice", body.RootElement.GetProperty("requestedBy").GetString());

        var disabled = new HttpTicketClient(new StubFactory(handler),
            Options.Create(Settings()), NullLogger<HttpTicketClient>.Instance);
        Assert.False(disabled.Enabled);
        Assert.Null(await disabled.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await disabled.CreateAsync("tenant-a", "payments-api", "SEV-2", "x", "alice", default)).Succeeded);

        var failing = new HttpTicketClient(
            new StubFactory(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            Options.Create(Settings(ticketing: new TicketingOptions
            {
                Enabled = true, BaseUrl = "https://tickets.example.com/"
            })), NullLogger<HttpTicketClient>.Instance);
        Assert.Null(await failing.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await failing.CreateAsync("tenant-a", "payments-api", "SEV-2", "x", "alice", default)).Succeeded);
    }

    [Fact]
    public async Task TelemetryReaderReadsBoundedSignalsAndFailsClosed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK,
            """{"signals":[{"kind":"alert","name":"HighErrorRate","status":"firing","value":"4.1%","summary":"5xx above threshold","observedAt":"2026-12-28T09:25:00Z"},{"kind":"metric","name":"http_5xx_rate","status":"normal","value":"0.1%"}]}"""));
        var reader = new HttpTelemetryReader(new StubFactory(handler),
            Options.Create(Settings(telemetry: new TelemetryOptions
            {
                Enabled = true, BaseUrl = "https://telemetry.example.com/", Token = "telemetry-token",
                TimeoutSeconds = 5, MaxSignals = 1
            })), NullLogger<HttpTelemetryReader>.Instance);

        var signals = await reader.ReadRecentAsync("tenant-a", "payments-api", default);
        var signal = Assert.Single(signals!);
        Assert.Equal("alert", signal.Kind);
        Assert.Equal("HighErrorRate", signal.Name);
        Assert.Equal("firing", signal.Status);
        Assert.Equal("4.1%", signal.Value);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("https://telemetry.example.com/signals?service=payments-api", request.Uri.ToString());
        Assert.Equal("Bearer", request.Authorization!.Scheme);
        Assert.Equal("telemetry-token", request.Authorization.Parameter);

        var disabled = new HttpTelemetryReader(new StubFactory(handler),
            Options.Create(Settings()), NullLogger<HttpTelemetryReader>.Instance);
        Assert.False(disabled.Enabled);
        Assert.Null(await disabled.ReadRecentAsync("tenant-a", "payments-api", default));

        var failing = new HttpTelemetryReader(
            new StubFactory(new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable))),
            Options.Create(Settings(telemetry: new TelemetryOptions
            {
                Enabled = true, BaseUrl = "https://telemetry.example.com/"
            })), NullLogger<HttpTelemetryReader>.Instance);
        Assert.Null(await failing.ReadRecentAsync("tenant-a", "payments-api", default));

        var malformed = new HttpTelemetryReader(
            new StubFactory(new RecordingHandler(_ => Json(HttpStatusCode.OK, """{"other":[]}"""))),
            Options.Create(Settings(telemetry: new TelemetryOptions
            {
                Enabled = true, BaseUrl = "https://telemetry.example.com/"
            })), NullLogger<HttpTelemetryReader>.Instance);
        Assert.Null(await malformed.ReadRecentAsync("tenant-a", "payments-api", default));
    }

    [Fact]
    public async Task ExternalToolNeverFollowsRedirectsToAnyHost()
    {
        foreach (var location in new[]
                 {
                     "http://169.254.169.254/latest/meta-data/",
                     "http://127.0.0.1:8080/admin",
                     "https://status.example.com/moved"
                 })
        {
            var handler = new RecordingHandler(_ =>
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found)
                {
                    Content = new StringContent("""{"secret":"should not be returned"}""")
                };
                redirect.Headers.Location = new Uri(location);
                return redirect;
            });
            var tool = new ConfigurableHttpTool(StatusTool("status.example.com"),
                new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);

            var result = await tool.InvokeAsync(
                new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

            Assert.False(result.Succeeded);
            Assert.Contains("redirect", result.Observation);
            Assert.DoesNotContain("secret", result.Observation);
            // Only the allowed host was contacted; the redirect target was never requested.
            var request = Assert.Single(handler.Requests);
            Assert.Equal("https://status.example.com/api/payments-api", request.Uri.ToString());
        }
    }

    [Fact]
    public async Task AdaptersRejectResponseBodiesLargerThanTheByteLimit()
    {
        var oversized = new string('a', IntegrationLimits.MaxResponseBytes + 1);
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(oversized)
        });

        var tool = new ConfigurableHttpTool(StatusTool("status.example.com"),
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);
        var toolResult = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);
        Assert.False(toolResult.Succeeded);
        Assert.Contains("too large", toolResult.Observation);

        var ticketing = new HttpTicketClient(new StubFactory(handler),
            Options.Create(Settings(ticketing: new TicketingOptions
            {
                Enabled = true, BaseUrl = "https://tickets.example.com/", TimeoutSeconds = 5
            })), NullLogger<HttpTicketClient>.Instance);
        Assert.Null(await ticketing.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await ticketing.CreateAsync("tenant-a", "payments-api", "SEV-2", "x", "alice", default)).Succeeded);

        var telemetry = new HttpTelemetryReader(new StubFactory(handler),
            Options.Create(Settings(telemetry: new TelemetryOptions
            {
                Enabled = true, BaseUrl = "https://telemetry.example.com/", TimeoutSeconds = 5
            })), NullLogger<HttpTelemetryReader>.Instance);
        Assert.Null(await telemetry.ReadRecentAsync("tenant-a", "payments-api", default));

        var logs = new HttpLogReader(new StubFactory(handler),
            Options.Create(Settings(logs: new LogsOptions
            {
                Enabled = true, BaseUrl = "https://logs.example.com/", TimeoutSeconds = 5
            })), NullLogger<HttpLogReader>.Instance);
        Assert.Null(await logs.ReadRecentAsync("tenant-a", "payments-api", default));

        var health = new HttpServiceHealthProbe(new StubFactory(handler),
            Options.Create(Settings(health: new HealthProbeOptions
            {
                Enabled = true, BaseUrl = "https://health.example.com/", TimeoutSeconds = 5
            })), TimeProvider.System, NullLogger<HttpServiceHealthProbe>.Instance);
        Assert.Null(await health.ProbeAsync("tenant-a", "payments-api", default));

        var kubernetes = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);
        Assert.Null(await kubernetes.ListRecentAsync("tenant-a", "payments-api", default));

        var jira = new JiraTicketPublisher(new StubFactory(handler),
            Options.Create(Settings(jira: new JiraOptions
            {
                Enabled = true,
                BaseUrl = "https://example.atlassian.net/",
                ProjectKey = "OPS",
                UserEmail = "bot@example.com",
                ApiToken = "token"
            })), NullLogger<JiraTicketPublisher>.Instance);
        Assert.False((await jira.PublishAsync(Ticket(), default)).Succeeded);
    }

    [Fact]
    public async Task ByteLimitIsEnforcedOnTheStreamWhenContentLengthIsMissing()
    {
        var handler = new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamingContent(IntegrationLimits.MaxResponseBytes + 1)
        });
        var tool = new ConfigurableHttpTool(StatusTool("status.example.com"),
            new StubFactory(handler), NullLogger<ConfigurableHttpTool>.Instance);

        var result = await tool.InvokeAsync(
            new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

        Assert.False(result.Succeeded);
        Assert.Contains("too large", result.Observation);
    }

    [Fact]
    public async Task AdaptersTreatNonObjectJsonRootAsMalformed()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, "[]"));

        var ticketing = new HttpTicketClient(new StubFactory(handler),
            Options.Create(Settings(ticketing: new TicketingOptions
            {
                Enabled = true, BaseUrl = "https://tickets.example.com/", TimeoutSeconds = 5
            })), NullLogger<HttpTicketClient>.Instance);
        Assert.Null(await ticketing.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await ticketing.CreateAsync("tenant-a", "payments-api", "SEV-2", "x", "alice", default)).Succeeded);

        var telemetry = new HttpTelemetryReader(new StubFactory(handler),
            Options.Create(Settings(telemetry: new TelemetryOptions
            {
                Enabled = true, BaseUrl = "https://telemetry.example.com/", TimeoutSeconds = 5
            })), NullLogger<HttpTelemetryReader>.Instance);
        Assert.Null(await telemetry.ReadRecentAsync("tenant-a", "payments-api", default));

        var logs = new HttpLogReader(new StubFactory(handler),
            Options.Create(Settings(logs: new LogsOptions
            {
                Enabled = true, BaseUrl = "https://logs.example.com/", TimeoutSeconds = 5
            })), NullLogger<HttpLogReader>.Instance);
        Assert.Null(await logs.ReadRecentAsync("tenant-a", "payments-api", default));

        var health = new HttpServiceHealthProbe(new StubFactory(handler),
            Options.Create(Settings(health: new HealthProbeOptions
            {
                Enabled = true, BaseUrl = "https://health.example.com/", TimeoutSeconds = 5
            })), TimeProvider.System, NullLogger<HttpServiceHealthProbe>.Instance);
        Assert.Null(await health.ProbeAsync("tenant-a", "payments-api", default));

        var kubernetes = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);
        Assert.Null(await kubernetes.ListRecentAsync("tenant-a", "payments-api", default));
    }

    [Fact]
    public async Task IncidentContextReportsUnavailableForTicketingTelemetryLogsAndKubernetesOnTimeoutMalformedAndOversizedAndLabelsHealthCatalogFallback()
    {
        var now = DateTimeOffset.Parse("2026-12-28T09:30:00Z");
        var health = new ServiceHealth("tenant-a", "payments-api", "degraded", "Elevated 503 rate.", now);
        var local = new IncidentTicket(Guid.NewGuid(), "tenant-a", "INC-LOCAL", "payments-api", "SEV-2",
            "local seeded ticket must not appear", "open", "alice", now);

        // Per-adapter matrix. Timeout, malformed JSON and oversized bodies all make the enabled
        // read adapters fail closed instead of throwing or returning fabricated data. Service health
        // keeps its documented catalog fallback and the observation labels it as such.
        var modes = new (string Name, HttpMessageHandler Handler)[]
        {
            ("timeout", new TimingOutHandler()),
            ("malformed", new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{not-json")
            })),
            ("oversized", new RecordingHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(new string('a', IntegrationLimits.MaxResponseBytes + 1))
            }))
        };
        foreach (var mode in modes)
        {
            var factory = new StubFactory(mode.Handler);
            var ticketing = new HttpTicketClient(factory,
                Options.Create(Settings(ticketing: new TicketingOptions
                {
                    Enabled = true, BaseUrl = "https://tickets.example.com/", TimeoutSeconds = 1
                })), NullLogger<HttpTicketClient>.Instance);
            var telemetry = new HttpTelemetryReader(factory,
                Options.Create(Settings(telemetry: new TelemetryOptions
                {
                    Enabled = true, BaseUrl = "https://telemetry.example.com/", TimeoutSeconds = 1
                })), NullLogger<HttpTelemetryReader>.Instance);
            var logs = new HttpLogReader(factory,
                Options.Create(Settings(logs: new LogsOptions
                {
                    Enabled = true, BaseUrl = "https://logs.example.com/", TimeoutSeconds = 1
                })), NullLogger<HttpLogReader>.Instance);
            var probe = new HttpServiceHealthProbe(factory,
                Options.Create(Settings(health: new HealthProbeOptions
                {
                    Enabled = true, BaseUrl = "https://health.example.com/", TimeoutSeconds = 1
                })), TimeProvider.System, NullLogger<HttpServiceHealthProbe>.Instance);
            var kubernetes = new KubernetesWorkloadClient(factory,
                Options.Create(Settings(kubernetes: new KubernetesOptions
                {
                    Enabled = true, BaseUrl = "https://k8s.example.com/", Namespace = "ops",
                    Token = "k8s-token", TimeoutSeconds = 1
                })), TimeProvider.System, NullLogger<KubernetesWorkloadClient>.Instance);
            var jira = JiraPublisher(factory, mode.Handler);

            // Direct adapter surfaces: every read returns null/failed, and ticketing create and Jira
            // publish fail closed with a failed outcome.
            Assert.Null(await ticketing.ListOpenAsync("tenant-a", "payments-api", default));
            Assert.False((await ticketing.CreateAsync("tenant-a", "payments-api", "SEV-2", "x", "alice", default)).Succeeded);
            Assert.Null(await telemetry.ReadRecentAsync("tenant-a", "payments-api", default));
            Assert.Null(await logs.ReadRecentAsync("tenant-a", "payments-api", default));
            Assert.Null(await probe.ProbeAsync("tenant-a", "payments-api", default));
            Assert.Null(await kubernetes.ListRecentAsync("tenant-a", "payments-api", default));
            Assert.False((await jira.PublishAsync(Ticket(), default)).Succeeded);

            var tool = new GetIncidentContextTool(
                new StubServiceStore(health), probe, new StubTicketStore([local]),
                ticketing, telemetry, kubernetes, logs);

            var result = await tool.InvokeAsync(
                new Dictionary<string, string> { ["service"] = "payments-api" }, Context, default);

            Assert.True(result.Succeeded, mode.Name);
            Assert.Contains("Health: payments-api: degraded", result.Observation);
            Assert.Contains("catalog fallback", result.Observation);
            Assert.Contains("Open incidents: ticketing is unavailable", result.Observation);
            Assert.Contains("Telemetry: unavailable", result.Observation);
            Assert.Contains("Recent deployments: unavailable.", result.Observation);
            Assert.Contains("Recent logs: unavailable.", result.Observation);
            Assert.DoesNotContain("INC-LOCAL", result.Observation, StringComparison.Ordinal);
            Assert.DoesNotContain("local seeded ticket", result.Observation, StringComparison.Ordinal);
        }
    }

    private static JiraTicketPublisher JiraPublisher(
        IHttpClientFactory factory, HttpMessageHandler? _ = null) =>
        new(factory,
            Options.Create(Settings(jira: new JiraOptions
            {
                Enabled = true,
                BaseUrl = "https://example.atlassian.net/",
                ProjectKey = "OPS",
                UserEmail = "bot@example.com",
                ApiToken = "token"
            })), NullLogger<JiraTicketPublisher>.Instance);

    private static JiraTicketPublisher JiraPublisher(HttpMessageHandler handler) =>
        JiraPublisher(new StubFactory(handler));

    [Fact]
    public async Task KubernetesReaderIgnoresMalformedItemsAndScalarSections()
    {
        var handler = new RecordingHandler(_ => Json(HttpStatusCode.OK, """
            {"items":[1,"text",[],{"metadata":[]},{"metadata":{"name":42}},
             {"metadata":{"name":"bad-spec"},"spec":[],"status":[]},
             {"metadata":{"name":"payments-api"},"spec":{"replicas":2,"template":{"spec":{"containers":[1]}}},"status":{"readyReplicas":0,"conditions":[1,{"lastUpdateTime":"not-a-date"}]}}]}
            """));
        var reader = new KubernetesWorkloadClient(new StubFactory(handler),
            Options.Create(Settings(kubernetes: KubernetesOptions())), TimeProvider.System,
            NullLogger<KubernetesWorkloadClient>.Instance);

        var listed = await reader.ListRecentAsync("tenant-a", null, default);

        Assert.NotNull(listed);
        var deployment = Assert.Single(listed!, item => item.Name == "payments-api");
        Assert.Equal("unknown", deployment.Image);
        Assert.Equal(2, deployment.DesiredReplicas);
        Assert.Equal(0, deployment.ReadyReplicas);
        // A named item with malformed sections falls back to safe defaults instead of throwing.
        Assert.Contains(listed!, item =>
            item.Name == "bad-spec" && item.Image == "unknown" && item.DesiredReplicas == 1);
    }

    private static ExternalToolOptions StatusTool(string allowedHost) => new()
    {
        Name = "status_lookup",
        Description = "Reads an external status page.",
        UrlTemplate = "https://status.example.com/api/{service}",
        Parameters = ["service"],
        AllowedHosts = [allowedHost]
    };

    private static IncidentTicket Ticket() => new(
        Guid.NewGuid(), "tenant-a", "INC-1", "payments-api", "SEV-2",
        "503s for a subset of merchants", "Open", "alice", DateTimeOffset.UtcNow);

    private static IntegrationOptions Settings(
        JiraOptions? jira = null, TicketWebhookOptions? webhook = null, KubernetesOptions? kubernetes = null,
        LogsOptions? logs = null, HealthProbeOptions? health = null,
        TicketingOptions? ticketing = null, TelemetryOptions? telemetry = null) => new()
    {
        Jira = jira ?? new JiraOptions(),
        TicketWebhook = webhook ?? new TicketWebhookOptions(),
        Health = health ?? new HealthProbeOptions(),
        Logs = logs ?? new LogsOptions(),
        Ticketing = ticketing ?? new TicketingOptions(),
        Telemetry = telemetry ?? new TelemetryOptions(),
        Kubernetes = kubernetes ?? new KubernetesOptions()
    };

    private static KubernetesOptions KubernetesOptions() => new()
    {
        Enabled = true,
        BaseUrl = "https://k8s.example.com/",
        Namespace = "ops",
        Token = "k8s-token",
        TimeoutSeconds = 5,
        MaxReplicas = 10,
        MaxDeployments = 20
    };

    private static string KubernetesDeploymentList() => """
        {
          "items": [
            {
              "metadata": { "name": "payments-api", "creationTimestamp": "2026-12-20T10:00:00Z" },
              "spec": {
                "replicas": 3,
                "template": { "spec": { "containers": [
                  { "name": "api", "image": "registry.example.com/payments-api:1.4.2" } ] } }
              },
              "status": {
                "readyReplicas": 2,
                "conditions": [ { "type": "Progressing", "lastUpdateTime": "2026-12-28T09:00:00Z" } ]
              }
            },
            {
              "metadata": { "name": "search-api", "creationTimestamp": "2026-12-01T10:00:00Z" },
              "spec": {
                "replicas": 2,
                "template": { "spec": { "containers": [ { "image": "search:1.0" } ] } }
              },
              "status": { "readyReplicas": 2 }
            }
          ]
        }
        """;

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body) };

    private sealed record RecordedRequest(
        HttpMethod Method, Uri Uri, System.Net.Http.Headers.AuthenticationHeaderValue? Authorization,
        string? Body, string? ContentType);

    /// <summary>Captures the request before the caller disposes it, including its JSON body.</summary>
    /// <summary>Streams a body of a known length without a Content-Length header.</summary>
    private sealed class StreamingContent(int length) : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context)
        {
            var chunk = System.Text.Encoding.UTF8.GetBytes(new string('a', 4096));
            var written = 0;
            while (written < length)
            {
                var count = Math.Min(chunk.Length, length - written);
                await stream.WriteAsync(chunk.AsMemory(0, count));
                written += count;
            }
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    private sealed class TimingOutHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken ct)
        {
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            var contentType = request.Content?.Headers.ContentType?.MediaType;
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, request.Headers.Authorization, body, contentType));
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class SharedHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient Client { get; } = new(handler, disposeHandler: false);
        public HttpClient CreateClient(string name) => Client;
    }

    private sealed class RecordingPublisher : ITicketPublisher
    {
        public string Name => "jira";
        public bool Enabled => true;
        public List<IncidentTicket> Tickets { get; } = [];

        public Task<TicketPublishResult> PublishAsync(IncidentTicket ticket, CancellationToken ct)
        {
            Tickets.Add(ticket);
            return Task.FromResult(TicketPublishResult.Delivered("OPS-42"));
        }
    }

    private sealed class StubTicketStore(IReadOnlyList<IncidentTicket>? tickets = null) : IIncidentTicketStore
    {
        public int CreateCalls { get; private set; }

        public Task<IReadOnlyList<IncidentTicket>> ListAsync(
            string tenantId, string? service, string? status, int take, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<IncidentTicket>>(tickets ?? []);

        public Task<IncidentTicket> CreateAsync(
            string tenantId, string service, string severity, string summary, string createdBy,
            DateTimeOffset now, CancellationToken ct)
        {
            CreateCalls++;
            return Task.FromResult(new IncidentTicket(Guid.NewGuid(), tenantId, "INC-1", service, severity,
                summary, "Open", createdBy, now));
        }

        public Task<IncidentTicket?> ResolveAsync(
            Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct) =>
            Task.FromResult<IncidentTicket?>(null);
    }

    private sealed class StubServiceStore(ServiceHealth? health) : IServiceHealthStore
    {
        public Task<IReadOnlyList<ServiceHealth>> ListAsync(string tenantId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ServiceHealth>>(health is null ? [] : [health]);

        public Task<ServiceHealth?> GetAsync(string tenantId, string name, CancellationToken ct) =>
            Task.FromResult(health is not null &&
                            string.Equals(health.Name, name, StringComparison.OrdinalIgnoreCase)
                ? health
                : null);

        public Task UpsertAsync(ServiceHealth health, CancellationToken ct) => Task.CompletedTask;

        public Task RecordRestartAsync(string tenantId, string name, DateTimeOffset at, CancellationToken ct) =>
            Task.CompletedTask;
    }

    private sealed class StubProbe(bool enabled, ServiceHealth? live = null) : IServiceHealthProbe
    {
        public bool Enabled => enabled;
        public Task<ServiceHealth?> ProbeAsync(string tenantId, string service, CancellationToken ct) =>
            Task.FromResult(live);
    }

    private sealed class StubDeployments(bool enabled, IReadOnlyList<DeploymentInfo>? items = null) : IDeploymentReader
    {
        public bool Enabled => enabled;
        public Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(
            string tenantId, string? service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DeploymentInfo>?>(enabled ? items : null);
    }

    private sealed class StubLogs(bool enabled, IReadOnlyList<string>? lines = null) : ILogReader
    {
        public bool Enabled => enabled;
        public Task<IReadOnlyList<string>?> ReadRecentAsync(
            string tenantId, string service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>?>(enabled ? lines : null);
    }

    private sealed class StubTicketingReader(bool enabled, IReadOnlyList<TicketSummary>? tickets = null) : ITicketReader
    {
        public bool Enabled => enabled;
        public Task<IReadOnlyList<TicketSummary>?> ListOpenAsync(
            string tenantId, string? service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TicketSummary>?>(enabled ? tickets : null);
    }

    private sealed class StubTicketCreator(bool enabled, TicketCreateResult? result = null) : ITicketCreator
    {
        public bool Enabled => enabled;
        public int Calls { get; private set; }
        public Task<TicketCreateResult> CreateAsync(
            string tenantId, string service, string severity, string summary, string requestedBy,
            CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(result ?? TicketCreateResult.Failed("dispatch failed"));
        }
    }

    private sealed class StubTelemetry(bool enabled, IReadOnlyList<TelemetrySignal>? signals = null) : ITelemetryReader
    {
        public bool Enabled => enabled;
        public Task<IReadOnlyList<TelemetrySignal>?> ReadRecentAsync(
            string tenantId, string service, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<TelemetrySignal>?>(enabled ? signals : null);
    }
}
