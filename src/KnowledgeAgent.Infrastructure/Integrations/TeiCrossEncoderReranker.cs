using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Cross-encoder reranking through a Text Embeddings Inference <c>/rerank</c> endpoint. It only ever
/// sees passages that already passed the ACL recheck, and any failure falls back to the local BM25
/// reranker: retrieval quality should degrade, not disappear.
/// </summary>
public sealed class TeiCrossEncoderReranker(
    IHttpClientFactory clients,
    Bm25ChunkReranker fallback,
    IOptions<RerankingOptions> options,
    ILogger<TeiCrossEncoderReranker> logger) : IChunkReranker
{
    public const string HttpClientName = "reranker";

    public async Task<IReadOnlyList<RetrievedChunk>> RerankAsync(
        string question, IReadOnlyList<RetrievedChunk> candidates, int limit, CancellationToken ct)
    {
        if (candidates.Count == 0 || limit <= 0) return [];
        var settings = options.Value;
        var slice = candidates.Take(Math.Clamp(settings.MaxCandidates, 1, 100)).ToArray();

        try
        {
            var client = clients.CreateClient(HttpClientName);
            using var response = await client.PostAsJsonAsync("rerank", new
            {
                query = question,
                texts = slice.Select(chunk => chunk.Text).ToArray(),
                model = settings.Model,
                top_n = Math.Min(limit, slice.Length)
            }, ct);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogDebug("Cross-encoder returned {StatusCode}; using BM25 fallback", (int)response.StatusCode);
                return fallback.Rerank(question, candidates, limit);
            }

            var body = await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, ct);
            List<TeiScore>? scored;
            try
            {
                scored = JsonSerializer.Deserialize<List<TeiScore>>(body, TeiJson);
            }
            catch (JsonException)
            {
                scored = null;
            }
            if (scored is null || scored.Count == 0)
                return fallback.Rerank(question, candidates, limit);

            var ranked = scored
                .Where(score => score.Index >= 0 && score.Index < slice.Length)
                .OrderByDescending(score => score.Score)
                .Take(limit)
                .Select(score => slice[score.Index] with { Score = Math.Round(score.Score, 6) })
                .ToArray();

            return ranked.Length == 0 ? fallback.Rerank(question, candidates, limit) : ranked;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            logger.LogDebug("Cross-encoder unavailable: {ErrorType}; using BM25 fallback", ex.GetType().Name);
            return fallback.Rerank(question, candidates, limit);
        }
    }

    private static readonly JsonSerializerOptions TeiJson = new(JsonSerializerDefaults.Web);

    private sealed class TeiScore
    {
        public int Index { get; set; }
        public double Score { get; set; }
    }
}
