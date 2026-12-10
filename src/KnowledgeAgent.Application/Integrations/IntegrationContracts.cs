using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Application.Integrations;

/// <summary>
/// A side channel that mirrors a locally recorded incident into an external tracker. The local row
/// stays authoritative: a tracker outage must not lose the ticket or fail the agent run.
/// </summary>
public interface ITicketPublisher
{
    string Name { get; }
    bool Enabled { get; }
    Task<TicketPublishResult> PublishAsync(IncidentTicket ticket, CancellationToken ct);
}

public sealed record TicketPublishResult(bool Succeeded, string? Reference = null, string? Error = null)
{
    public static TicketPublishResult Delivered(string? reference = null) => new(true, reference);
    public static TicketPublishResult Failed(string error) => new(false, Error: error);
}

/// <summary>
/// Live status for one service. When configured it replaces seeded data; when it cannot answer,
/// callers fall back to the catalog so an outage does not blind the agent.
/// </summary>
public interface IServiceHealthProbe
{
    bool Enabled { get; }
    Task<ServiceHealth?> ProbeAsync(string tenantId, string service, CancellationToken ct);
}
