using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;

namespace KnowledgeAgent.Infrastructure.Tools;

public sealed class GetOpenIncidentsTool(IIncidentTicketStore tickets, ITicketReader ticketing) : IAgentTool
{
    private const int OpenTicketLimit = 100;

    public ToolDescriptor Descriptor { get; } = new(
        "get_open_incidents",
        "List open incident tickets for the tenant, optionally filtered to one service, from the " +
        "configured ticketing system or the local tracker when no external system is enabled.",
        [new ToolParameter("service", "string", "Service name to filter by.", Required: false)],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var service = ToolArguments.Get(arguments, "service");
        if (ticketing.Enabled)
        {
            var external = await ticketing.ListOpenAsync(context.TenantId, service, ct);
            if (external is null)
                return ToolResult.Fail("The ticketing integration is unavailable; no tickets were read.");
            if (external.Count == 0)
                return ToolResult.Ok(service is null
                    ? "No open incident tickets in ticketing."
                    : $"No open incident tickets for '{service}' in ticketing.");

            var externalBuilder = new StringBuilder();
            foreach (var ticket in external)
                externalBuilder.AppendLine(
                    $"{ticket.Reference} [{ticket.Severity}] {ticket.Status}: {ticket.Summary}" +
                    (ticket.CreatedAt is null ? "" : $" (opened {ticket.CreatedAt:u})"));
            externalBuilder.AppendLine($"(source: ticketing; showing up to {external.Count} tickets)");
            return ToolResult.Ok(externalBuilder.ToString().Trim());
        }

        var open = await tickets.ListAsync(context.TenantId, service, "open", OpenTicketLimit, ct);
        if (open.Count == 0)
            return ToolResult.Ok(service is null
                ? "No open incident tickets."
                : $"No open incident tickets for '{service}'.");

        var builder = new StringBuilder();
        foreach (var ticket in open)
            builder.AppendLine($"{ticket.Reference} [{ticket.Severity}] {ticket.Service}: {ticket.Summary} (opened {ticket.CreatedAt:u})");
        // Never let a capped list read as a complete one.
        if (open.Count == OpenTicketLimit)
            builder.AppendLine($"(showing the newest {OpenTicketLimit}; more open tickets may exist)");
        return ToolResult.Ok(builder.ToString().Trim());
    }
}
