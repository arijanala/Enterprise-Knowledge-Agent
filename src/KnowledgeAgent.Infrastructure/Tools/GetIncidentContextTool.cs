using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// One read-only snapshot for an incident: health with dependencies, open tickets, recent
/// deployments and recent logs. A section whose integration is disabled or unavailable says so, so
/// missing data is never read as a clean bill of health.
/// </summary>
public sealed class GetIncidentContextTool(
    IServiceHealthStore services,
    IServiceHealthProbe probe,
    IIncidentTicketStore tickets,
    IDeploymentReader deployments,
    ILogReader logs) : IAgentTool
{
    private const int MaxObservationChars = 3600;
    private const int MaxIncidentLines = 5;
    private const int MaxDeploymentLines = 5;
    private const int MaxLogLines = 12;
    private const int MaxLogLineChars = 240;

    public ToolDescriptor Descriptor { get; } = new(
        "get_incident_context",
        "Build one incident context for a service: current health and dependencies, open incident " +
        "tickets, recent deployments and recent logs when configured.",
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

        var open = await tickets.ListAsync(context.TenantId, service, "open", MaxIncidentLines + 1, ct);
        if (open.Count == 0)
            builder.AppendLine("Open incidents: none.");
        else
        {
            builder.AppendLine($"Open incidents (newest {Math.Min(open.Count, MaxIncidentLines)}):");
            foreach (var ticket in open.Take(MaxIncidentLines))
                builder.AppendLine(
                    $"  {ticket.Reference} [{ticket.Severity}] {ticket.Status}: {ticket.Summary} " +
                    $"(opened {ticket.CreatedAt:u})");
            if (open.Count > MaxIncidentLines)
                builder.AppendLine("  (more open incidents exist)");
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
        var text = $"Health: {health.Name}: {health.Status} — {health.Summary} " +
                   $"(updated {health.UpdatedAt:u}, {source}";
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
