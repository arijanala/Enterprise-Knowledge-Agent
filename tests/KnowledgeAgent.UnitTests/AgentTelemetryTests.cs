using System.Diagnostics.Metrics;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using KnowledgeAgent.Infrastructure.Integrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// Smoke tests for the agent instruments. They assert that the loop and the approval gate emit the
/// measurements the dashboards and alerts depend on, with the documented low-cardinality tags.
/// </summary>
public sealed class AgentTelemetryTests
{
    private static readonly AccessScope Scope = new(
        "tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { "engineering" },
        new HashSet<string> { "employee" }, false);

    [Fact]
    public async Task ACompletedRunEmitsOutcomeToolAndModelMetrics()
    {
        using var capture = new MetricCapture();
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("telemetry_search", parameters: [new ToolParameter("query", "string", "query")]);
        var model = new ScriptedAgentModel(
            Tool("telemetry_search", new() { ["query"] = "503" }),
            Answer("done"));
        var runner = CreateRunner(model, store, [tool]);

        await runner.StartAsync(new StartAgentRun("investigate the queue"), "alice", Scope, default);

        Assert.True(capture.Contains("agent.runs.started"));
        Assert.True(capture.Contains("agent.runs.finished", ("outcome", "completed"), ("reason", "none")));
        Assert.True(capture.Contains("agent.execution.duration", ("outcome", "completed")));
        Assert.True(capture.Contains("agent.run.steps", ("outcome", "completed")));
        Assert.True(capture.Contains("agent.tool.calls", ("tool", "telemetry_search"), ("outcome", "succeeded")));
        Assert.True(capture.Contains("agent.tool.duration", ("tool", "telemetry_search")));
        Assert.True(capture.Contains("agent.model.calls", ("outcome", "ok")));
        Assert.True(capture.Contains("agent.model.duration"));
    }

    [Fact]
    public async Task APrivilegedRunEmitsTheApprovalRequest()
    {
        using var capture = new MetricCapture();
        var store = new InMemoryAgentRunStore();
        var tool = new StubTool("telemetry_restart", requiresApproval: true,
            parameters: [new ToolParameter("service", "string", "service")]);
        var model = new ScriptedAgentModel(Tool("telemetry_restart", new() { ["service"] = "payments-api" }));
        var runner = CreateRunner(model, store, [tool]);

        var run = await runner.StartAsync(new StartAgentRun("restart the payment API"), "alice", Scope, default);

        Assert.Equal(AgentRunStatus.WaitingForApproval, run.Status);
        Assert.True(capture.Contains("agent.approvals.requested", ("tool", "telemetry_restart")));
        Assert.True(capture.Contains("agent.runs.finished", ("outcome", "waiting_for_approval")));
    }

    [Fact]
    public async Task ARejectedModelActionEmitsAGuardrailReason()
    {
        using var capture = new MetricCapture();
        var store = new InMemoryAgentRunStore();
        var model = new ScriptedAgentModel(
            Tool("telemetry_unregistered", new() { ["name"] = "prod" }),
            Answer("That tool does not exist."));
        var runner = CreateRunner(model, store, [new StubTool("telemetry_search")]);

        await runner.StartAsync(new StartAgentRun("do something unsafe"), "alice", Scope, default);

        Assert.True(capture.Contains("agent.guardrails", ("reason", "unknown_tool")));
    }

    [Fact]
    public void IntegrationObservabilityRecordsReasonAndPublishesEnabledState()
    {
        using var capture = new MetricCapture();
        IntegrationObservability.Record(
            "ticketing", "list", false, IntegrationReasons.InvalidResponse);

        Assert.True(capture.Contains("agent.integration.calls",
            ("provider", "ticketing"), ("operation", "list"),
            ("outcome", "failed"), ("reason", "invalid_response")));
        Assert.Equal(IntegrationReasons.InvalidResponse,
            IntegrationObservability.Classify(new System.Text.Json.JsonException()));
        Assert.Equal(IntegrationReasons.Timeout,
            IntegrationObservability.Classify(new TaskCanceledException()));
        Assert.Equal(IntegrationReasons.Unavailable,
            IntegrationObservability.Classify(new HttpRequestException()));
        Assert.Equal(IntegrationReasons.Error,
            IntegrationObservability.Classify(new InvalidOperationException()));

        var options = new IntegrationOptions();
        options.Jira.Enabled = true;
        options.Kubernetes.Enabled = true;
        IntegrationObservability.ReportConfiguration(NullLogger.Instance, options);
        var snapshot = AgentTelemetry.Integrations.Snapshot().ToArray();
        Assert.Contains(snapshot, m => Tag(m, "provider") == "jira" && m.Value == 1);
        Assert.Contains(snapshot, m => Tag(m, "provider") == "kubernetes" && m.Value == 1);
        Assert.Contains(snapshot, m => Tag(m, "provider") == "ticketing" && m.Value == 0);
        Assert.Contains(snapshot, m => Tag(m, "provider") == "external_tools" && m.Value == 0);
    }

    private static string Tag(Measurement<long> measurement, string key)
    {
        foreach (var tag in measurement.Tags)
            if (tag.Key == key) return tag.Value?.ToString() ?? string.Empty;
        return string.Empty;
    }

    private static AgentRunner CreateRunner(
        IAgentModel model,
        IAgentRunStore store,
        IAgentTool[] toolset)
    {
        var options = Options.Create(new AgentOptions
        {
            MaxSteps = 8,
            TimeoutSeconds = 30,
            MaxObservationChars = 2000,
            MaxGoalChars = 500
        });
        return new AgentRunner(store, new ToolRegistry(toolset), model, options,
            new FixedTimeProvider(DateTimeOffset.UtcNow), NullLogger<AgentRunner>.Instance);
    }

    private static string Tool(string name, Dictionary<string, string> arguments) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "next step", action = "tool", tool = name, arguments });

    private static string Answer(string answer) =>
        System.Text.Json.JsonSerializer.Serialize(new { thought = "done", action = "answer", answer });

    private sealed class MetricCapture : IDisposable
    {
        private const string MeterName = "KnowledgeAgent.Agent";
        private readonly MeterListener _listener;
        private readonly List<Measurement> _measurements = [];
        private readonly object _gate = new();

        public MetricCapture()
        {
            _listener = new MeterListener
            {
                InstrumentPublished = (instrument, listener) =>
                {
                    if (instrument.Meter.Name == MeterName) listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, tags));
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, _) => Record(instrument, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, tags));
            _listener.Start();
        }

        public bool Contains(string instrument, params (string Key, string Value)[] tags)
        {
            lock (_gate)
            {
                return _measurements.Any(measurement =>
                    measurement.Instrument == instrument &&
                    tags.All(tag => measurement.Tags.TryGetValue(tag.Key, out var value) && value == tag.Value));
            }
        }

        private void Record(Instrument instrument, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            var copy = tags.ToArray()
                .ToDictionary(pair => pair.Key, pair => pair.Value?.ToString() ?? string.Empty);
            lock (_gate) _measurements.Add(new Measurement(instrument.Name, copy));
        }

        public void Dispose() => _listener.Dispose();

        private sealed record Measurement(string Instrument, IReadOnlyDictionary<string, string> Tags);
    }
}
