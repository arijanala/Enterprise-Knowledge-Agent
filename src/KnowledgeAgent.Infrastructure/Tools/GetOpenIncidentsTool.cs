using System.Text;
using KnowledgeAgent.Application.Agent;

namespace KnowledgeAgent.Infrastructure.Tools;

public sealed class GetOpenIncidentsTool(IIncidentTicketStore tickets) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        "get_open_incidents",
        "List open incident tickets for the tenant, optionally filtered to one service.",
        [new ToolParameter("service", "string", "Service name to filter by.", Required: false)],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var service = ToolArguments.Get(arguments, "service");
        var open = await tickets.ListOpenAsync(context.TenantId, service, ct);
        if (open.Count == 0)
            return ToolResult.Ok(service is null
                ? "No open incident tickets."
                : $"No open incident tickets for '{service}'.");

        var builder = new StringBuilder();
        foreach (var ticket in open)
            builder.AppendLine($"{ticket.Reference} [{ticket.Severity}] {ticket.Service}: {ticket.Summary} (opened {ticket.CreatedAt:u})");
        return ToolResult.Ok(builder.ToString().Trim());
    }
}
