using System.Diagnostics;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application.Runbooks;

/// <summary>One authorized passage. Text is only ever returned after the PostgreSQL ACL recheck.</summary>
public sealed record RunbookPassage(Guid DocumentId, string DocumentName, int ChunkIndex, string Text, double Score);

public sealed record RunbookSearchResult(
    IReadOnlyList<RunbookPassage> Passages,
    IReadOnlyList<Guid> CandidateDocumentIds,
    int RetrievedCandidates,
    int RejectedCandidates);

public interface IRunbookSearch
{
    Task<RunbookSearchResult> SearchAsync(string query, AccessScope scope, int? limit, CancellationToken ct);
}

/// <summary>
/// The retrieval half of the original answer path, without generation: embed, search the vector
/// index, then recheck every candidate against PostgreSQL before returning it. This is the single
/// place the agent may read the corpus from.
/// </summary>
public sealed class RunbookSearch(
    IVectorSearch search,
    IDocumentRepository documents,
    IChunkReranker reranker,
    IOptions<RetrievalOptions> options,
    ILogger<RunbookSearch> logger) : IRunbookSearch
{
    public const int MinQueryLength = 3;
    public const int MaxQueryLength = 2000;

    public async Task<RunbookSearchResult> SearchAsync(string query, AccessScope scope, int? limit, CancellationToken ct)
    {
        var term = (query ?? string.Empty).Trim();
        if (term.Length is < MinQueryLength or > MaxQueryLength)
            throw new DocumentValidationException(
                $"Search text must be between {MinQueryLength} and {MaxQueryLength} characters.");

        var retrievalOptions = options.Value;
        var maxResults = Math.Clamp(limit ?? retrievalOptions.DefaultLimit, 1, retrievalOptions.MaxLimit);
        var candidateLimit = retrievalOptions.Hybrid || retrievalOptions.Rerank
            ? Math.Min(retrievalOptions.MaxCandidateChunks, Math.Max(maxResults, maxResults * retrievalOptions.CandidateMultiplier))
            : maxResults;

        using var activity = RagTelemetry.ActivitySource.StartActivity("runbooks.search");
        activity?.SetTag("tenant.id", scope.TenantId);
        activity?.SetTag("runbooks.limit", maxResults);
        activity?.SetTag("runbooks.candidate_limit", candidateLimit);

        var retrievalStarted = Stopwatch.GetTimestamp();
        var chunks = await search.SearchAsync(term, scope, candidateLimit, ct);
        RagTelemetry.RetrievalDuration.Record(Stopwatch.GetElapsedTime(retrievalStarted).TotalSeconds);
        activity?.SetTag("runbooks.retrieved_candidates", chunks.Count);

        // PostgreSQL is authoritative. A delayed Qdrant ACL update can cause a stale payload to be
        // returned, but it can never grant access here.
        var candidateIds = chunks.Select(c => c.DocumentId).Distinct().ToArray();
        var records = (await documents.GetManyAsync(candidateIds, scope.TenantId, ct))
            .ToDictionary(document => document.Id);
        var grants = await documents.GetGrantsAsync(records.Keys, ct);

        var authorized = new List<RetrievedChunk>(chunks.Count);
        var rejected = 0;
        foreach (var chunk in chunks)
        {
            if (!records.TryGetValue(chunk.DocumentId, out var document))
            {
                rejected++;
                continue;
            }
            // Documents mid-reindex or not Ready are skipped without raising a security signal.
            if (!document.IsRetrievable) continue;
            if (!scope.CanRead(document, grants))
            {
                rejected++;
                continue;
            }
            authorized.Add(chunk);
        }

        if (rejected > 0)
        {
            // Log identifiers and counts only; never passage text.
            RagTelemetry.SecurityRejections.Add(rejected, new KeyValuePair<string, object?>("tenant.id", scope.TenantId));
            logger.LogWarning("Rejected {RejectedChunkCount} runbook passages after authoritative ACL recheck", rejected);
        }

        var ranked = retrievalOptions.Rerank
            ? await reranker.RerankAsync(term, authorized, maxResults, ct)
            : authorized.Take(maxResults).ToArray();

        activity?.SetTag("runbooks.authorized_passages", ranked.Count);
        return new RunbookSearchResult(
            ranked.Select(c => new RunbookPassage(c.DocumentId, c.DocumentName, c.ChunkIndex, c.Text, c.Score)).ToArray(),
            candidateIds,
            chunks.Count,
            rejected);
    }
}
