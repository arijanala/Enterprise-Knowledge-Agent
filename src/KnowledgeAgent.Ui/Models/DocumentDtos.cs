namespace KnowledgeAgent.Ui.Models;

public sealed record DocumentGrantDto(string PrincipalType, string PrincipalId);

public sealed record AdminDocumentDto(
    Guid Id,
    string Name,
    string Department,
    string State,
    string? ContentType,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    string? FailureReason,
    IReadOnlyList<DocumentGrantDto> Grants,
    int Attempts,
    string? ContentHash,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? ProcessingStartedAt);

public sealed record AdminDocumentPageDto(IReadOnlyList<AdminDocumentDto> Items, int TotalCount);
