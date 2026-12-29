namespace KnowledgeAgent.Domain;

public enum PrincipalType { User, Group, Role }
public enum PermissionLevel { Read }
public enum DocumentState { Pending, Processing, Ready, Failed, Deleting }
public enum OutboxMessageType { DocumentAclUpdated, DocumentDeleted, DocumentVectorsCleanup }

/// <summary>
/// A document is owned by exactly one tenant. State controls whether the document can be
/// retrieved and downloaded; ACLs are evaluated separately and never replace state checks.
/// </summary>
public sealed record DocumentRecord(
    Guid Id,
    string TenantId,
    string Name,
    string Department,
    string StorageKey,
    DocumentState State,
    DateTimeOffset CreatedAt,
    string? ContentType = null,
    long SizeBytes = 0,
    string? ContentHash = null,
    string? FailureReason = null,
    int Attempts = 0,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? ProcessingStartedAt = null)
{
    public bool IsRetrievable => State == DocumentState.Ready;
}

public sealed record DocumentGrant(Guid DocumentId, PrincipalType PrincipalType, string PrincipalId, PermissionLevel Permission);

/// <summary>One grant evaluated against a reader. Diagnostic only; retrieval uses <see cref="AccessScope.CanRead"/>.</summary>
public sealed record GrantCheck(
    DocumentGrant Grant,
    bool AppliesToDocument,
    bool GrantsRead,
    bool MatchesPrincipal)
{
    public bool Counts => AppliesToDocument && GrantsRead && MatchesPrincipal;
}

/// <summary>
/// An ACL verdict with its reasoning. <see cref="Allowed"/> is exactly what
/// <see cref="AccessScope.CanRead"/> returns for the same arguments; document state is deliberately
/// not part of it, because the retrieval path enforces state separately.
/// </summary>
public sealed record ReadDecision(bool Allowed, string Reason, IReadOnlyList<GrantCheck> Grants);

public sealed record AccessScope(string TenantId, IReadOnlySet<string> UserIds, IReadOnlySet<string> Groups, IReadOnlySet<string> Roles, bool IsAdministrator)
{
    /// <summary>
    /// Pure ACL evaluation. Callers must also enforce tenant equality and document state.
    /// Administrator is tenant-wide but never cross-tenant.
    /// </summary>
    public bool CanRead(DocumentRecord doc, IEnumerable<DocumentGrant> grants) =>
        doc.TenantId == TenantId && (IsAdministrator ||
            grants.Any(g => g.DocumentId == doc.Id && g.Permission == PermissionLevel.Read && MatchesPrincipal(g)));

    /// <summary>
    /// Explains a read decision for an administrator supporting a user. It must never be used to
    /// authorize a request: it allocates and its <see cref="ReadDecision.Allowed"/> is only a mirror
    /// of <see cref="CanRead"/>.
    /// </summary>
    public ReadDecision Explain(DocumentRecord doc, IEnumerable<DocumentGrant> grants)
    {
        var checks = grants.Select(grant => new GrantCheck(
            grant,
            AppliesToDocument: grant.DocumentId == doc.Id,
            GrantsRead: grant.Permission == PermissionLevel.Read,
            MatchesPrincipal: MatchesPrincipal(grant))).ToArray();

        if (doc.TenantId != TenantId)
            return new ReadDecision(false,
                $"The document belongs to tenant '{doc.TenantId}', not '{TenantId}'. No grant crosses a tenant boundary.",
                checks);

        if (IsAdministrator)
            return new ReadDecision(true,
                "Administrator access is implicit for every document in the tenant.", checks);

        var counted = checks.FirstOrDefault(check => check.Counts);
        if (counted is not null)
            return new ReadDecision(true,
                $"Granted by {counted.Grant.PrincipalType.ToString().ToLowerInvariant()} '{counted.Grant.PrincipalId}'.",
                checks);

        return new ReadDecision(false, checks.Length == 0
            ? "The document has no grants, so only administrators can read it."
            : "No grant applies to this document and names this reader's id, groups or roles.", checks);
    }

    private bool MatchesPrincipal(DocumentGrant grant) => grant.PrincipalType switch
    {
        PrincipalType.User => UserIds.Contains(grant.PrincipalId),
        PrincipalType.Group => Groups.Contains(grant.PrincipalId),
        PrincipalType.Role => Roles.Contains(grant.PrincipalId),
        _ => false
    };
}

public sealed record RetrievedChunk(Guid DocumentId, string DocumentName, string Text, double Score, int ChunkIndex = 0);

public sealed record DocumentChunk(int Index, string Text, float[] Vector);

public sealed record OutboxMessage(Guid Id, OutboxMessageType Type, string Payload, int Attempts, DateTimeOffset CreatedAt);
