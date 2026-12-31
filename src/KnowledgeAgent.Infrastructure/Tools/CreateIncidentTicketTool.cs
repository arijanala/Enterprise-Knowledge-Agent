using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Infrastructure.Integrations;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// Creates an incident ticket. This is a write action, so the descriptor requires human approval;
/// the runner executes only the stored, approved arguments. When an external ticketing integration
/// is enabled the ticket is created there and a failure is reported instead of falling back to the
/// local store.
/// </summary>
public sealed class CreateIncidentTicketTool(
    IIncidentTicketStore tickets,
    ITicketCreator ticketing,
    IEnumerable<ITicketPublisher> publishers,
    TimeProvider clock) : IAgentTool
{
    private static readonly string[] Severities = ["SEV-1", "SEV-2", "SEV-3", "SEV-4"];

    public ToolDescriptor Descriptor { get; } = new(
        "create_incident_ticket",
        "Open an incident ticket in the configured ticketing system, or in the local tracker when " +
        "no external ticketing is configured. Creating a ticket requires a recorded human approval.",
        [
            new ToolParameter("service", "string", "Affected service name."),
            new ToolParameter("summary", "string", "One or two sentences describing the customer or service impact."),
            new ToolParameter("severity", "string", "SEV-1 to SEV-4. Defaults to SEV-3.", Required: false)
        ],
        RequiresApproval: true,
        Impact: "Creates an incident ticket in the configured ticketing system (or the local tracker " +
                "when no external ticketing is configured). The agent has no undo action for a ticket.",
        Reversible: false);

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

        if (ticketing.Enabled)
        {
            var created = await ticketing.CreateAsync(
                context.TenantId, service, severity, summary, context.UserId, ct, context.OperationId);
            if (created.Succeeded && !string.IsNullOrWhiteSpace(created.Reference))
            {
                return ToolResult.Ok(
                    $"Created {created.Reference} for {service} at {severity}: {summary} (source: ticketing)");
            }
            if (created.OutcomeUnknown)
            {
                return ToolResult.Unknown(created.Message ??
                    "The ticketing outcome is unknown; a ticket may have been created. It will not be retried automatically.");
            }
            return ToolResult.Fail(created.Message ??
                "The ticketing request was rejected; no ticket was created.");
        }

        var ticket = await tickets.CreateAsync(context.TenantId, service, severity, summary,
            context.UserId, clock.GetUtcNow(), ct, context.UserDisplayName);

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
            catch (Exception ex)
            {
                published = TicketPublishResult.Failed(
                    "publisher failed", IntegrationObservability.Classify(ex));
            }

            IntegrationObservability.Record(
                publisher.Name, "publish", published.Succeeded,
                published.Reason ?? (published.Succeeded ? IntegrationReasons.Ok : IntegrationReasons.Error));
            builder.Append(published.Succeeded
                ? published.Reference is null
                    ? $"; synced to {publisher.Name}"
                    : $"; {publisher.Name} {published.Reference}"
                : $"; {publisher.Name} sync failed (the local ticket is unaffected)");
        }

        return ToolResult.Ok(builder.ToString());
    }
}
