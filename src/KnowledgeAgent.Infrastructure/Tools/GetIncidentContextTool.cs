using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// One read-only snapshot for an incident: health with dependencies, open tickets, telemetry
/// signals, recent deployments and recent logs. A section whose integration is disabled or
/// unavailable says so, so missing data is never read as a clean bill of health. When external
/// ticketing is enabled the local ticket store is not used as a fallback.
/// </summary>
public sealed class GetIncidentContextTool(
    IServiceHealthStore services,
    IServiceHealthProbe probe,
    IIncidentTicketStore tickets,
    ITicketReader ticketing,
    ITelemetryReader telemetry,
    IDeploymentReader deployments,
    ILogReader logs) : IAgentTool
{
    private const int MaxObservationChars = 3600;
    private const int MaxIncidentLines = 5;
    private const int MaxTelemetryLines = 8;
    private const int MaxTelemetryLineChars = 260;
    private const int MaxDeploymentLines = 5;
    private const int MaxLogLines = 12;
    private const int MaxLogLineChars = 240;

    public ToolDescriptor Descriptor { get; } = new(
        "get_incident_context",
        "Build one incident context for a service: current health and dependencies, open incident " +
        "tickets, telemetry signals, recent deployments and recent logs when configured.",
        [new ToolParameter("service", "string", "Service name such as payments-api.")],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var service = ToolArguments.Get(arguments, "service");
        if (service is null) return ToolResult.Fail("The 'service' argument is required.");

        var builder = new StringBuilder();
        builder.AppendLine($"Incident context for '{service}'");

        // Live status wins over the catalog, as in get_service_health.
        var live = await probe.ProbeAsync(context.TenantId, service, ct);
        var stored = live is null ? await services.GetAsync(context.TenantId, service, ct) : null;
        if (live is not null)
            builder.AppendLine(FormatHealth(live, "live"));
        else if (stored is not null)
            builder.AppendLine(FormatHealth(stored, probe.Enabled ? "catalog fallback" : "catalog"));
        else
            builder.AppendLine("Health: unknown service; no status is stored for it.");

        if (!ticketing.Enabled)
        {
            var open = await tickets.ListAsync(context.TenantId, service, "open", MaxIncidentLines + 1, ct);
            if (open.Count == 0)
                builder.AppendLine("Open incidents: none.");
            else
            {
                builder.AppendLine($"Open incidents (source: local catalog, newest {Math.Min(open.Count, MaxIncidentLines)}):");
                foreach (var ticket in open.Take(MaxIncidentLines))
                    builder.AppendLine(
                        $"  {ticket.Reference} [{ticket.Severity}] {ticket.Status}: {ticket.Summary} " +
                        $"(opened {ticket.CreatedAt:u})");
                if (open.Count > MaxIncidentLines)
                    builder.AppendLine("  (more open incidents exist)");
            }
        }
        else
        {
            var open = await ticketing.ListOpenAsync(context.TenantId, service, ct);
            if (open is null)
                builder.AppendLine("Open incidents: ticketing is unavailable; no ticket data was read.");
            else if (open.Count == 0)
                builder.AppendLine("Open incidents (source: ticketing): none.");
            else
            {
                builder.AppendLine($"Open incidents (source: ticketing, newest {Math.Min(open.Count, MaxIncidentLines)}):");
                foreach (var ticket in open.Take(MaxIncidentLines))
                    builder.AppendLine(
                        $"  {ticket.Reference} [{ticket.Severity}] {ticket.Status}: {ticket.Summary}" +
                        (ticket.CreatedAt is null ? "" : $" (opened {ticket.CreatedAt:u})"));
                if (open.Count > MaxIncidentLines)
                    builder.AppendLine("  (more open incidents exist)");
            }
        }

        if (!deployments.Enabled)
            builder.AppendLine("Recent deployments: Kubernetes lookup is not enabled.");
        else
        {
            var listed = await deployments.ListRecentAsync(context.TenantId, service, ct);
            if (listed is null)
                builder.AppendLine("Recent deployments: unavailable.");
            else if (listed.Count == 0)
                builder.AppendLine("Recent deployments: none found.");
            else
            {
                builder.AppendLine("Recent deployments:");
                foreach (var deployment in listed.Take(MaxDeploymentLines))
                    builder.AppendLine(
                        $"  {deployment.Name}: {deployment.Status} " +
                        $"({deployment.ReadyReplicas}/{deployment.DesiredReplicas} ready), " +
                        $"image {deployment.Image}" +
                        (deployment.UpdatedAt is null ? "" : $", updated {deployment.UpdatedAt:u}"));
            }
        }

        if (!telemetry.Enabled)
            builder.AppendLine("Telemetry: telemetry collection is not enabled.");
        else
        {
            var signals = await telemetry.ReadRecentAsync(context.TenantId, service, ct);
            if (signals is null)
                builder.AppendLine("Telemetry: unavailable; no telemetry signals were read.");
            else if (signals.Count == 0)
                builder.AppendLine("Telemetry (source: telemetry): none reported.");
            else
            {
                builder.AppendLine("Telemetry (source: telemetry):");
                foreach (var signal in signals.Take(MaxTelemetryLines))
                {
                    var text = $"  [{signal.Kind}] {signal.Name}: {signal.Status}";
                    if (!string.IsNullOrWhiteSpace(signal.Value)) text += $" {signal.Value}";
                    if (!string.IsNullOrWhiteSpace(signal.Summary)) text += $" — {signal.Summary}";
                    if (signal.ObservedAt is not null) text += $" (observed {signal.ObservedAt:u})";
                    builder.AppendLine(Truncate(text, MaxTelemetryLineChars));
                }
                if (signals.Count > MaxTelemetryLines)
                    builder.AppendLine($"  (showing the newest {MaxTelemetryLines} signals)");
            }
        }

        if (!logs.Enabled)
            builder.AppendLine("Recent logs: log collection is not enabled.");
        else
        {
            var lines = await logs.ReadRecentAsync(context.TenantId, service, ct);
            if (lines is null)
                builder.AppendLine("Recent logs: unavailable.");
            else if (lines.Count == 0)
                builder.AppendLine("Recent logs: none.");
            else
            {
                builder.AppendLine("Recent logs (newest first):");
                foreach (var line in lines.Take(MaxLogLines))
                    builder.AppendLine($"  {Truncate(line, MaxLogLineChars)}");
                if (lines.Count > MaxLogLines)
                    builder.AppendLine($"  (showing the newest {MaxLogLines} lines)");
            }
        }

        return ToolResult.Ok(Truncate(builder.ToString().Trim(), MaxObservationChars));
    }

    private static string FormatHealth(ServiceHealth health, string source)
    {
        var label = health.Source ?? source;
        var freshness = health.Stale ? ", stale" : "";
        var text = $"Health: {health.Name}: {health.Status} — {health.Summary} " +
                   $"(updated {health.UpdatedAt:u}, {label}{freshness}";
        text += health.LastRestartAt is null ? ")" : $", last restart {health.LastRestartAt:u})";
        if (health.Dependencies is { Count: > 0 })
        {
            var dependencies = string.Join(", ", health.Dependencies.Select(dependency =>
                dependency.Summary is null
                    ? $"{dependency.Name} {dependency.Status}"
                    : $"{dependency.Name} {dependency.Status} ({dependency.Summary})"));
            text += $"\nDependencies: {dependencies}";
        }
        return text;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
