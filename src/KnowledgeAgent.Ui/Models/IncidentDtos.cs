namespace KnowledgeAgent.Ui.Models;

/// <summary>
/// The incident list, as returned by <c>GET /api/incidents</c>. <c>Source</c> is <c>local</c> or
/// <c>external</c>; <c>Status</c> is <c>ok</c>, <c>unavailable</c> or <c>unsupported</c>.
/// </summary>
public sealed record IncidentListDto(
    string Source,
    string Status,
    string? Message,
    IReadOnlyList<IncidentTicketDto> Tickets);

/// <summary>One incident ticket. Only local open tickets can be resolved here.</summary>
public sealed record IncidentTicketDto(
    string Source,
    Guid? Id,
    string Reference,
    string Service,
    string Severity,
    string Summary,
    string Status,
    string? CreatedBy,
    DateTimeOffset? CreatedAt,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAt,
    bool CanResolve,
    string? CreatedByDisplayName = null,
    string? ResolvedByDisplayName = null);
