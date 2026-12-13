using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Application;

public sealed record ManagedDocument(DocumentRecord Document, IReadOnlyList<DocumentGrant> Grants);
public sealed record ManagedDocumentPage(IReadOnlyList<ManagedDocument> Items, int TotalCount);

/// <summary>
/// Administrative document operations built on the same ingestion path the seeder uses, so a
/// document uploaded here is chunked, embedded and indexed exactly like a seeded runbook. Grants
/// are replaced through the repository, which writes the Qdrant ACL update to the outbox in the
/// same transaction as the relational change.
/// </summary>
public sealed class DocumentAdminService(
    IDocumentRepository documents,
    IDocumentStorage storage,
    DocumentUploadService uploads,
    ILogger<DocumentAdminService> logger)
{
    public const int MaxGrants = 100;

    public async Task<ManagedDocumentPage> ListAsync(
        string tenantId, string? query, int? skip, int? take, CancellationToken ct)
    {
        var (offset, pageSize) = DocumentPaging.Normalize(skip, take);
        var page = await documents.ListAllPageAsync(tenantId, query, offset, pageSize, ct);
        // One grant query for the whole page rather than one per row.
        var grants = await documents.GetGrantsAsync(page.Items.Select(document => document.Id), ct);
        var byDocument = grants.GroupBy(grant => grant.DocumentId)
            .ToDictionary(group => group.Key, group => (IReadOnlyList<DocumentGrant>)group.ToArray());
        return new ManagedDocumentPage(
            page.Items.Select(document => new ManagedDocument(
                document, byDocument.GetValueOrDefault(document.Id, []))).ToArray(),
            page.TotalCount);
    }

    public async Task<ManagedDocument> UploadAsync(
        string tenantId, string fileName, string? department, string? contentType,
        Stream content, long declaredLength, CancellationToken ct)
    {
        var uploaded = await uploads.UploadAsync(tenantId, fileName, department, contentType, content, declaredLength, ct);
        var grants = await documents.GetGrantsAsync([uploaded.Document.Id], ct);
        logger.LogInformation("Document {DocumentId} accepted through the admin upload path", uploaded.Document.Id);
        return new ManagedDocument(uploaded.Document, grants);
    }

    public async Task<ManagedDocument?> GetAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var document = await documents.GetAsync(id, tenantId, ct);
        if (document is null) return null;
        var grants = await documents.GetGrantsAsync([id], ct);
        return new ManagedDocument(document, grants);
    }

    /// <summary>
    /// Principals that grants in this tenant name, which is what an administrator picks from when
    /// explaining a read decision. It is derived from grants, not an identity directory: a user who
    /// has never been granted anything does not appear.
    /// </summary>
    public async Task<IReadOnlyList<PrincipalSummary>> ListPrincipalsAsync(
        string tenantId, string? query, int? take, CancellationToken ct)
    {
        var principals = await documents.ListPrincipalsAsync(tenantId, ct);
        var term = query?.Trim();
        var matches = string.IsNullOrEmpty(term)
            ? principals
            : principals.Where(principal =>
                principal.PrincipalId.Contains(term, StringComparison.OrdinalIgnoreCase)).ToArray();

        return matches
            .OrderBy(principal => principal.PrincipalType)
            .ThenBy(principal => principal.PrincipalId, StringComparer.Ordinal)
            .Take(Math.Clamp(take ?? 50, 1, 200))
            .ToArray();
    }

    /// <summary>
    /// Replaces the read grants for a document. Administrator access is implicit, so the grant list
    /// only narrows what non-administrators can read.
    /// </summary>
    public async Task<ManagedDocument> ReplaceGrantsAsync(
        Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        if (grants.Count > MaxGrants)
            throw new DocumentValidationException($"A document may have at most {MaxGrants} grants.");

        var document = await documents.GetAsync(id, tenantId, ct)
                       ?? throw new ResourceNotFoundException("The document was not found.");

        var normalized = grants
            .Select(grant => new DocumentGrant(id, grant.PrincipalType, grant.PrincipalId.Trim(), PermissionLevel.Read))
            .Where(grant => grant.PrincipalId.Length > 0)
            .DistinctBy(grant => (grant.PrincipalType, grant.PrincipalId))
            .ToArray();

        var invalid = normalized.FirstOrDefault(grant => grant.PrincipalId.Length > 256);
        if (invalid is not null)
            throw new DocumentValidationException("A grant principal id must be 256 characters or fewer.");

        await documents.ReplaceGrantsAsync(id, tenantId, normalized, ct);
        logger.LogInformation("Replaced {GrantCount} grants for document {DocumentId}", normalized.Length, id);
        return new ManagedDocument(document, normalized);
    }

    /// <summary>
    /// Marks the document deleting, then removes it and enqueues the vector deletion. Ingestion in
    /// flight is never cut off: the owner has to let it finish, so a half-indexed document cannot be
    /// left behind.
    /// </summary>
    public async Task DeleteAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var document = await documents.GetAsync(id, tenantId, ct)
                       ?? throw new ResourceNotFoundException("The document was not found.");

        if (document.State == DocumentState.Processing)
            throw new ConflictException("The document is being ingested. Try again when it is ready or failed.");
        if (document.State == DocumentState.Deleting)
            throw new ConflictException("The document is already being deleted.");

        var marked = await documents.TryTransitionStateAsync(id, tenantId, document.State, document.Attempts,
            DocumentState.Deleting, "Deletion requested.", ct);
        if (!marked)
            throw new ConflictException("The document changed state before it could be deleted. Retry.");

        await documents.DeleteAsync(id, tenantId, ct);
        try
        {
            await storage.DeleteAsync(document.StorageKey, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The row and vectors are gone; a leftover file is reported, not resurrected as a row.
            logger.LogWarning("Stored file for document {DocumentId} could not be removed: {ErrorType}",
                id, ex.GetType().Name);
        }
    }
}
