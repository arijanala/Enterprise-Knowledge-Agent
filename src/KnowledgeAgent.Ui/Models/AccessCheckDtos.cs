namespace KnowledgeAgent.Ui.Models;

public sealed record GrantCheckDto(
    string PrincipalType,
    string PrincipalId,
    bool AppliesToDocument,
    bool GrantsRead,
    bool MatchesPrincipal,
    bool Counts);

/// <summary>A principal named by a grant in the tenant, offered as a pickable reader.</summary>
public sealed record PrincipalDto(string PrincipalType, string PrincipalId, int GrantCount);

/// <summary>An ACL verdict for one hypothetical reader, with the reason for it.</summary>
public sealed record AccessCheckDto(
    Guid DocumentId,
    string DocumentName,
    string DocumentState,
    bool Retrievable,
    string Subject,
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> Roles,
    bool Allowed,
    string Reason,
    IReadOnlyList<GrantCheckDto> Grants);
