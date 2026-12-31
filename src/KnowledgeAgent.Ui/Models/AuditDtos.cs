namespace KnowledgeAgent.Ui.Models;

/// <summary>One recorded governance event, as returned by <c>GET /api/admin/audit</c>.</summary>
public sealed record AuditEntryDto(
    Guid Id,
    string ActorId,
    string Action,
    string ResourceType,
    string? ResourceId,
    string? Detail,
    string? CorrelationId,
    DateTimeOffset CreatedAt,
    string? ActorDisplayName = null);
