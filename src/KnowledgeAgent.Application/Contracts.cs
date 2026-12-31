using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Application;

/// <summary>
/// Append-only administrative audit event. Details never contain document or answer text.
/// <see cref="ActorDisplayName"/> is an optional display-only snapshot; <see cref="ActorId"/> is the
/// authoritative subject id for audit correlation and authorization.
/// </summary>
public sealed record AuditEntry(Guid Id, string ActorId, string Action, string ResourceType, string? ResourceId, string? Detail, string? CorrelationId, DateTimeOffset CreatedAt, string? ActorDisplayName = null);

/// <summary>One page of documents plus the unpaged match count for a pager.</summary>
public sealed record DocumentPage(IReadOnlyList<DocumentRecord> Items, int TotalCount);

public static class DocumentPaging
{
    public const int DefaultPageSize = 25;
    public const int MaxPageSize = 100;

    public static (int Skip, int Take) Normalize(int? skip, int? take) =>
        (Math.Max(0, skip ?? 0), Math.Clamp(take ?? DefaultPageSize, 1, MaxPageSize));

    public static IReadOnlyList<DocumentRecord> Filter(IEnumerable<DocumentRecord> documents, string? query)
    {
        var term = query?.Trim();
        var all = documents as IReadOnlyList<DocumentRecord> ?? documents.ToArray();
        if (string.IsNullOrEmpty(term)) return all;
        return all.Where(d =>
                d.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                d.Department.Contains(term, StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }
}

/// <summary>
/// A prompt-only model request. The agent loop replaces this with a tool-calling contract; until
/// then the only consumer is the OpenCode adapter.
/// </summary>
public sealed record LlmRequest(string Prompt);

public sealed record LlmResponse(string Answer, string Model);

public sealed record PrincipalSummary(PrincipalType PrincipalType, string PrincipalId, int GrantCount);
public sealed record UploadedDocument(DocumentRecord Document, bool Created);

public sealed record DocumentAclPayload(string TenantId, Guid DocumentId, IReadOnlyList<DocumentGrant> Grants);
public sealed record DocumentDeletedPayload(string TenantId, Guid DocumentId);
public sealed record DocumentVectorCleanupPayload(string TenantId, Guid DocumentId);

public interface IDocumentRepository
{
    Task<IReadOnlyList<DocumentRecord>> ListReadableAsync(AccessScope scope, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> ListAllAsync(string tenantId, CancellationToken ct);

    /// <summary>
    /// Paged, optionally filtered listing. The default keeps any repository (including in-memory
    /// and test doubles) working; the PostgreSQL adapter overrides it with a database-side query.
    /// </summary>
    async Task<DocumentPage> ListReadablePageAsync(
        AccessScope scope, string? query, bool onlyReady, int skip, int take, CancellationToken ct)
    {
        IReadOnlyList<DocumentRecord> matches = DocumentPaging.Filter(await ListReadableAsync(scope, ct), query);
        if (onlyReady) matches = matches.Where(d => d.IsRetrievable).ToArray();
        return new DocumentPage(matches.Skip(skip).Take(take).ToArray(), matches.Count);
    }

    async Task<DocumentPage> ListAllPageAsync(
        string tenantId, string? query, int skip, int take, CancellationToken ct)
    {
        var matches = DocumentPaging.Filter(await ListAllAsync(tenantId, ct), query);
        return new DocumentPage(matches.Skip(skip).Take(take).ToArray(), matches.Count);
    }
    Task<IReadOnlyList<DocumentGrant>> GetGrantsAsync(IEnumerable<Guid> documentIds, CancellationToken ct);
    Task<DocumentRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> GetManyAsync(IEnumerable<Guid> ids, string tenantId, CancellationToken ct);
    Task<DocumentRecord?> FindByContentHashAsync(string tenantId, string contentHash, CancellationToken ct);
    Task SaveAsync(DocumentRecord document, CancellationToken ct);
    Task<IReadOnlyList<DocumentRecord>> ClaimPendingAsync(int max, CancellationToken ct);
    Task RequeueStaleProcessingAsync(DateTimeOffset olderThan, CancellationToken ct);
    Task RequeueFailedAsync(DateTimeOffset olderThan, int maxAttempts, CancellationToken ct);
    Task<bool> TryTransitionStateAsync(Guid id, string tenantId, DocumentState expectedState, int expectedAttempts,
        DocumentState state, string? failureReason, CancellationToken ct);
    Task ReplaceGrantsAsync(Guid id, string tenantId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct);
    Task DeleteAsync(Guid id, string tenantId, CancellationToken ct);

    /// <summary>
    /// Queues a durable cleanup of vector points for a document whose ingestion failed after the
    /// index was touched. The default is a no-op for repositories without an outbox.
    /// </summary>
    Task EnqueueVectorCleanupAsync(string tenantId, Guid documentId, CancellationToken ct) => Task.CompletedTask;
    Task<IReadOnlyList<PrincipalSummary>> ListPrincipalsAsync(string tenantId, CancellationToken ct);
}

public interface IVectorSearch
{
    Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct);
}

/// <summary>
/// Ranks only passages that have already passed the authoritative tenant and ACL check. Async
/// because a cross-encoder is a network call; local rankers complete synchronously.
/// </summary>
public interface IChunkReranker
{
    Task<IReadOnlyList<RetrievedChunk>> RerankAsync(
        string question, IReadOnlyList<RetrievedChunk> candidates, int limit, CancellationToken ct);
}

public interface IVectorAclWriter
{
    Task ReplaceDocumentAclAsync(string tenantId, Guid documentId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct);
    Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct);
}

public interface IVectorIndexWriter
{
    Task EnsureCollectionAsync(CancellationToken ct);
    Task ReplaceDocumentChunksAsync(DocumentRecord document, IReadOnlyList<DocumentGrant> grants, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct);
    Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct);
}

public interface IEmbeddingClient
{
    string ModelId { get; }
    int Dimensions { get; }
    Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct);
    async Task<IReadOnlyList<float[]>> EmbedBatchAsync(IReadOnlyList<string> texts, bool isQuery, CancellationToken ct)
    {
        var vectors = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
            vectors[i] = await EmbedAsync(texts[i], isQuery, ct);
        return vectors;
    }
}

public interface ILlmClient
{
    Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct);
}

public interface IDocumentStorage
{
    Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct);
    Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct);
    Task DeleteAsync(string storageKey, CancellationToken ct);
}

public interface IDocumentTextExtractor
{
    bool Supports(string fileName);
    Task<string> ExtractAsync(Stream content, string fileName, CancellationToken ct);
}

public interface ITextChunker
{
    IReadOnlyList<string> Chunk(string text);
}

public interface IOutboxStore
{
    Task<IReadOnlyList<OutboxMessage>> ClaimAsync(int max, CancellationToken ct);
    Task MarkProcessedAsync(Guid id, CancellationToken ct);
    Task MarkFailedAsync(Guid id, string error, DateTimeOffset nextAttemptAt, CancellationToken ct);
}

public interface IAuditLog
{
    Task RecordAsync(string tenantId, string actorId, string action, string resourceType, string? resourceId,
        string? detail, string? correlationId, CancellationToken ct);

    /// <summary>
    /// Records an event with an optional display-only label captured from authenticated claims. The
    /// default keeps stores that do not persist labels working; <paramref name="actorId"/> remains
    /// the authoritative identity.
    /// </summary>
    Task RecordAsync(string tenantId, string actorId, string? actorDisplayName, string action, string resourceType,
        string? resourceId, string? detail, string? correlationId, CancellationToken ct) =>
        RecordAsync(tenantId, actorId, action, resourceType, resourceId, detail, correlationId, ct);
    Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct);
    Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct);
}
