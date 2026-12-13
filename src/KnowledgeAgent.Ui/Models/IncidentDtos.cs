namespace KnowledgeAgent.Ui.Models;

/// <summary>One incident ticket, as returned by <c>GET /api/incidents</c>.</summary>
public sealed record IncidentTicketDto(
    Guid Id,
    string Reference,
    string Service,
    string Severity,
    string Summary,
    string Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAt);
