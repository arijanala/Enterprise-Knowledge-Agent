namespace KnowledgeAgent.Ui.Models;

/// <summary>One service in the tenant catalog, as returned by <c>GET /api/services</c>.</summary>
public sealed record ServiceHealthDto(
    string Name,
    string Status,
    string Summary,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastRestartAt);
