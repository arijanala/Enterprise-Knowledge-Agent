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

public sealed record TicketPublishResult(
    bool Succeeded, string? Reference = null, string? Error = null, string? Reason = null)
{
    public static TicketPublishResult Delivered(string? reference = null) => new(true, reference, Reason: "ok");
    public static TicketPublishResult Failed(string error, string? reason = null) => new(false, Error: error, Reason: reason);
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

/// <summary>
/// Read-only recent log lines for one service. Returns null when the integration is disabled or
/// unavailable, so callers can report that logs were not read instead of inventing them.
/// </summary>
public interface ILogReader
{
    bool Enabled { get; }
    Task<IReadOnlyList<string>?> ReadRecentAsync(string tenantId, string service, CancellationToken ct);
}

/// <summary>Read-only summary of one Kubernetes deployment, used as operational context.</summary>
public sealed record DeploymentInfo(
    string Name,
    string Image,
    int DesiredReplicas,
    int ReadyReplicas,
    string Status,
    DateTimeOffset? UpdatedAt);

public sealed record DeploymentScaleResult(bool Succeeded, string Message, bool OutcomeUnknown = false)
{
    public static DeploymentScaleResult Scaled(string message) => new(true, message);
    public static DeploymentScaleResult Failed(string message) => new(false, message);
    public static DeploymentScaleResult Unknown(string message) => new(false, message, OutcomeUnknown: true);
}

/// <summary>
/// Read-only deployment state from an external orchestrator. Returns null when the integration is
/// unavailable, so the agent reports that instead of inventing state.
/// </summary>
public interface IDeploymentReader
{
    bool Enabled { get; }
    Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(string tenantId, string? service, CancellationToken ct);
}

/// <summary>
/// The narrow write action: set the replica count of one deployment. The agent runner calls it only
/// for a stored call a person approved.
/// </summary>
public interface IDeploymentScaler
{
    bool Enabled { get; }
    Task<DeploymentScaleResult> ScaleAsync(string tenantId, string service, int replicas, CancellationToken ct);
}

/// <summary>Read-only open ticket summary from an external ticketing system.</summary>
public sealed record TicketSummary(
    string Reference,
    string Service,
    string Severity,
    string Status,
    string Summary,
    DateTimeOffset? CreatedAt);

public sealed record TicketCreateResult(bool Succeeded, string? Reference = null, string? Message = null, bool OutcomeUnknown = false)
{
    public static TicketCreateResult Created(string reference) =>
        new(true, Reference: reference, Message: $"Created ticket {reference}.");

    public static TicketCreateResult Failed(string message) => new(false, Message: message);

    public static TicketCreateResult Unknown(string message) => new(false, Message: message, OutcomeUnknown: true);
}

/// <summary>
/// Read-only ticket lookup. Returns null when the integration is unavailable, so callers report
/// ticketing as unavailable instead of inventing or falling back to other ticket data.
/// </summary>
public interface ITicketReader
{
    bool Enabled { get; }
    Task<IReadOnlyList<TicketSummary>?> ListOpenAsync(string tenantId, string? service, CancellationToken ct);
}

/// <summary>
/// The narrow ticketing write: create one ticket. The agent runner calls it only for a stored
/// create_incident_ticket call that a person approved.
/// </summary>
public interface ITicketCreator
{
    bool Enabled { get; }
    Task<TicketCreateResult> CreateAsync(
        string tenantId, string service, string severity, string summary, string requestedBy, CancellationToken ct);

    /// <summary>
    /// Creates one ticket with the stable operation ID. Adapters that support an idempotency header
    /// use it; older implementations keep their existing behavior through this default overload.
    /// </summary>
    Task<TicketCreateResult> CreateAsync(
        string tenantId, string service, string severity, string summary, string requestedBy,
        CancellationToken ct, string? operationId) =>
        CreateAsync(tenantId, service, severity, summary, requestedBy, ct);
}

/// <summary>One read-only incident signal: a metric, alert or recent event.</summary>
public sealed record TelemetrySignal(
    string Kind,
    string Name,
    string Status,
    string? Value,
    string? Summary,
    DateTimeOffset? ObservedAt);

/// <summary>
/// Read-only telemetry lookup for one service. Returns null when the integration is unavailable, so
/// callers report telemetry as unavailable instead of filling the gap with invented signals.
/// </summary>
public interface ITelemetryReader
{
    bool Enabled { get; }
    Task<IReadOnlyList<TelemetrySignal>?> ReadRecentAsync(string tenantId, string service, CancellationToken ct);
}
