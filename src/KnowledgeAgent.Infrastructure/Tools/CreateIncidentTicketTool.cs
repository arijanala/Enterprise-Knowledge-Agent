using System.Diagnostics;
using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;

namespace KnowledgeAgent.Infrastructure.Tools;

public sealed class CreateIncidentTicketTool(
    IIncidentTicketStore tickets,
    IEnumerable<ITicketPublisher> publishers,
    TimeProvider clock) : IAgentTool
{
    private static readonly string[] Severities = ["SEV-1", "SEV-2", "SEV-3", "SEV-4"];

    public ToolDescriptor Descriptor { get; } = new(
        "create_incident_ticket",
        "Open an incident ticket in the local tracker. Creating a ticket is reversible and does not require approval.",
        [
            new ToolParameter("service", "string", "Affected service name."),
            new ToolParameter("summary", "string", "One or two sentences describing the customer or service impact."),
            new ToolParameter("severity", "string", "SEV-1 to SEV-4. Defaults to SEV-3.", Required: false)
        ],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var service = ToolArguments.Get(arguments, "service");
        var summary = ToolArguments.Get(arguments, "summary");
        if (service is null) return ToolResult.Fail("The 'service' argument is required.");
        if (summary is null) return ToolResult.Fail("The 'summary' argument is required.");

        var severity = (ToolArguments.Get(arguments, "severity") ?? "SEV-3").ToUpperInvariant();
        if (!Severities.Contains(severity))
            return ToolResult.Fail($"Severity must be one of {string.Join(", ", Severities)}.");

        if (summary.Length > 1000) summary = summary[..1000];
        var ticket = await tickets.CreateAsync(context.TenantId, service, severity, summary,
            context.UserId, clock.GetUtcNow(), ct);

        var builder = new StringBuilder(
            $"Opened {ticket.Reference} for {ticket.Service} at {ticket.Severity}: {ticket.Summary}");
        foreach (var publisher in publishers.Where(publisher => publisher.Enabled))
        {
            TicketPublishResult published;
            try
            {
                published = await publisher.PublishAsync(ticket, ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                published = TicketPublishResult.Failed("publisher failed");
            }

            AgentTelemetry.IntegrationCalls.Add(1, new TagList
            {
                { "provider", publisher.Name },
                { "outcome", published.Succeeded ? "succeeded" : "failed" }
            });
            builder.Append(published.Succeeded
                ? published.Reference is null
                    ? $"; synced to {publisher.Name}"
                    : $"; {publisher.Name} {published.Reference}"
                : $"; {publisher.Name} sync failed (the local ticket is unaffected)");
        }

        return ToolResult.Ok(builder.ToString());
    }
}
