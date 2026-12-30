using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;

namespace KnowledgeAgent.Infrastructure.Tools;

public sealed class GetServiceHealthTool(IServiceHealthStore services, IServiceHealthProbe probe) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        "get_service_health",
        "Read the current status summary for one service, or for every known service when no name is given.",
        [new ToolParameter("service", "string", "Service name such as payments-api.", Required: false)],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var name = ToolArguments.Get(arguments, "service");
        if (name is not null)
        {
            // Live status wins; the catalog is the fallback, not the other way round.
            var live = await probe.ProbeAsync(context.TenantId, name, ct);
            if (live is not null) return ToolResult.Ok(Format(live, "live"));

            var health = await services.GetAsync(context.TenantId, name, ct);
            return health is null
                ? ToolResult.Fail($"Unknown service '{name}'. Known services are listed without an argument.")
                : ToolResult.Ok(Format(health, probe.Enabled ? "catalog fallback" : "catalog"));
        }

        var all = await services.ListAsync(context.TenantId, ct);
        if (all.Count == 0) return ToolResult.Ok("No service health data is configured for this tenant.");

        var builder = new StringBuilder();
        foreach (var service in all)
        {
            var live = probe.Enabled ? await probe.ProbeAsync(context.TenantId, service.Name, ct) : null;
            builder.AppendLine(live is not null
                ? Format(live, "live")
                : Format(service, probe.Enabled ? "catalog fallback" : "catalog"));
        }
        return ToolResult.Ok(builder.ToString().Trim());
    }

    private static string Format(Domain.ServiceHealth health, string source)
    {
        var label = health.Source ?? source;
        var freshness = health.Stale ? ", stale" : "";
        var text = $"{health.Name}: {health.Status} — {health.Summary} (updated {health.UpdatedAt:u}, {label}{freshness})";
        if (health.Dependencies is { Count: > 0 })
            text += $"; dependencies: {string.Join(", ", health.Dependencies.Select(d =>
                d.Summary is null ? $"{d.Name} {d.Status}" : $"{d.Name} {d.Status} ({d.Summary})"))}";
        return text;
    }
}
