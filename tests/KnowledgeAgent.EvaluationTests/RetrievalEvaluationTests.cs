using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Options;
using Xunit.Abstractions;

namespace KnowledgeAgent.EvaluationTests;

/// <summary>
/// Deterministic retrieval-quality gate. It scores the same labelled query set through three
/// strategies - vector-only, hybrid (RRF of vector and BM25), and hybrid plus rerank - and reports
/// recall@k, MRR and nDCG@k. The dense branch is a hashed bag-of-words stand-in so the suite needs no
/// embeddings service; fusion and reranking are the production implementations.
/// </summary>
public sealed class RetrievalEvaluationTests(ITestOutputHelper output)
{
    private const int K = 5;
    private const int CandidatePool = 20;

    [Fact]
    public void HybridRetrievalMeetsTheLabelledQualityGate()
    {
        var corpus = RetrievalCorpus.Chunks;
        var reranker = new Bm25ChunkReranker(Options.Create(new RetrievalOptions()));

        var scores = new Dictionary<string, (double Recall, double Mrr, double Ndcg)>
        {
            ["vector"] = default,
            ["hybrid"] = default,
            ["hybrid+rerank"] = default
        };
        var rows = new List<string>();

        foreach (var query in RetrievalCorpus.Queries)
        {
            var dense = Dense(corpus, query.Text);
            var lexical = Lexical(corpus, query.Text);
            var fused = QdrantVectorStore.FuseRanks(dense, lexical, CandidatePool, 60);
            var reranked = reranker.Rerank(query.Text, fused, K);

            var vectorScore = Metrics(dense.Take(K).ToArray(), query.Relevant);
            var hybridScore = Metrics(fused.Take(K).ToArray(), query.Relevant);
            var rerankScore = Metrics(reranked, query.Relevant);

            scores["vector"] = Add(scores["vector"], vectorScore);
            scores["hybrid"] = Add(scores["hybrid"], hybridScore);
            scores["hybrid+rerank"] = Add(scores["hybrid+rerank"], rerankScore);

            rows.Add($"{query.Text,-46} vector {vectorScore.Recall:0.00}  hybrid {hybridScore.Recall:0.00}  rerank {rerankScore.Recall:0.00}");
        }

        var count = RetrievalCorpus.Queries.Count;
        output.WriteLine($"Labeled queries: {count}, k={K}");
        foreach (var row in rows) output.WriteLine(row);
        foreach (var (strategy, score) in scores)
            output.WriteLine($"{strategy,-14} recall@{K} {score.Recall / count:0.000}  MRR {score.Mrr / count:0.000}  nDCG@{K} {score.Ndcg / count:0.000}");

        var vector = scores["vector"];
        var hybrid = scores["hybrid"];
        Assert.True(hybrid.Recall >= vector.Recall,
            $"Hybrid recall {hybrid.Recall:0.00} fell below vector-only {vector.Recall:0.00}.");
        Assert.True(hybrid.Mrr >= vector.Mrr - 0.0001,
            $"Hybrid MRR {hybrid.Mrr:0.000} fell below vector-only {vector.Mrr:0.000}.");
        Assert.True(hybrid.Recall / count >= 0.85,
            $"Hybrid recall@{K} {hybrid.Recall / count:0.000} is below the 0.85 gate.");
    }

    private static (double Recall, double Mrr, double Ndcg) Add(
        (double Recall, double Mrr, double Ndcg) total, (double Recall, double Mrr, double Ndcg) next) =>
        (total.Recall + next.Recall, total.Mrr + next.Mrr, total.Ndcg + next.Ndcg);

    private static (double Recall, double Mrr, double Ndcg) Metrics(
        IReadOnlyList<RetrievedChunk> ranked, IReadOnlySet<Guid> relevant)
    {
        if (relevant.Count == 0) return default;
        var hits = ranked.Count(chunk => relevant.Contains(chunk.DocumentId));
        var recall = (double)hits / relevant.Count;

        var mrr = 0d;
        for (var index = 0; index < ranked.Count; index++)
        {
            if (!relevant.Contains(ranked[index].DocumentId)) continue;
            mrr = 1d / (index + 1);
            break;
        }

        var dcg = 0d;
        for (var index = 0; index < ranked.Count; index++)
        {
            if (!relevant.Contains(ranked[index].DocumentId)) continue;
            dcg += 1d / Math.Log2(index + 2);
        }
        var ideal = Enumerable.Range(0, Math.Min(relevant.Count, ranked.Count))
            .Sum(index => 1d / Math.Log2(index + 2));
        return (recall, mrr, ideal == 0 ? 0 : dcg / ideal);
    }

    /// <summary>Dense stand-in: hashed term-frequency vector, cosine ranked. Deliberately weak.</summary>
    private static IReadOnlyList<RetrievedChunk> Dense(IReadOnlyList<CorpusChunk> corpus, string query)
    {
        var queryVector = Vectorize(query);
        return corpus
            .Select(chunk => (Chunk: chunk, Score: Cosine(queryVector, Vectorize(chunk.Text))))
            .OrderByDescending(item => item.Score)
            .ThenBy(item => item.Chunk.DocumentId)
            .Take(CandidatePool)
            .Select(item => item.Chunk.ToRetrieved(item.Score))
            .ToArray();
    }

    private static IReadOnlyList<RetrievedChunk> Lexical(IReadOnlyList<CorpusChunk> corpus, string query)
    {
        var chunks = corpus.Select(chunk => chunk.ToRetrieved(0)).ToArray();
        return Bm25ChunkReranker.Score(query, chunks)
            .Where(item => item.Score > 0)
            .OrderByDescending(item => item.Score)
            .Take(CandidatePool)
            .Select(item => item.Chunk with { Score = item.Score })
            .ToArray();
    }

    private static float[] Vectorize(string text)
    {
        var vector = new float[64];
        foreach (var token in Bm25ChunkReranker.Tokenize(text))
            vector[Math.Abs(token.GetHashCode()) % vector.Length] += 1f;
        var length = MathF.Sqrt(vector.Sum(value => value * value));
        if (length > 0)
            for (var index = 0; index < vector.Length; index++) vector[index] /= length;
        return vector;
    }

    private static double Cosine(float[] left, float[] right)
    {
        var dot = 0d;
        for (var index = 0; index < left.Length; index++) dot += left[index] * right[index];
        return dot;
    }
}

public sealed record CorpusChunk(Guid DocumentId, string DocumentName, string Text)
{
    public RetrievedChunk ToRetrieved(double score) => new(DocumentId, DocumentName, Text, score);
}

public static class RetrievalCorpus
{
    private static readonly Dictionary<string, Guid> Ids = new()
    {
        ["queue"] = Guid.Parse("11111111-1111-1111-1111-111111111111"),
        ["restart"] = Guid.Parse("22222222-2222-2222-2222-222222222222"),
        ["replication"] = Guid.Parse("33333333-3333-3333-3333-333333333333"),
        ["failover"] = Guid.Parse("44444444-4444-4444-4444-444444444444"),
        ["key-rotation"] = Guid.Parse("55555555-5555-5555-5555-555555555555"),
        ["severity"] = Guid.Parse("66666666-6666-6666-6666-666666666666"),
        ["vpn"] = Guid.Parse("77777777-7777-7777-7777-777777777777"),
        ["travel"] = Guid.Parse("88888888-8888-8888-8888-888888888888"),
        ["backlog"] = Guid.Parse("99999999-9999-9999-9999-999999999999"),
        ["cache"] = Guid.Parse("aaaaaaaa-1111-1111-1111-111111111111"),
        ["oncall"] = Guid.Parse("bbbbbbbb-1111-1111-1111-111111111111"),
        ["secrets"] = Guid.Parse("cccccccc-1111-1111-1111-111111111111")
    };

    public static IReadOnlyList<CorpusChunk> Chunks { get; } =
    [
        Chunk("queue", "payments-runbook.md",
            "When payments-api returns 503 errors, check the settlement queue depth first. A depth above ten thousand means the consumer pool is saturated."),
        Chunk("backlog", "payments-runbook.md",
            "A growing settlement backlog is drained by scaling the consumer deployment; do not delete queue messages to reduce depth."),
        Chunk("restart", "payments-runbook.md",
            "Restarting the payments API is a privileged action. It requires approval from a second administrator and records the restart time."),
        Chunk("replication", "database-runbook.md",
            "Database replication lag above thirty seconds triggers a warning; above five minutes it triggers the replication lag alert."),
        Chunk("failover", "database-runbook.md",
            "Manual failover to the replica requires the database on-call engineer and an incident ticket of severity SEV-2 or higher."),
        Chunk("cache", "database-runbook.md",
            "Vacuum and analyze run nightly. A bloated table slows queries but is never fixed by restarting the database."),
        Chunk("key-rotation", "security-runbook.md",
            "Rotate an API key every ninety days. Key rotation is performed in the secrets vault; the old key is revoked after the new key is deployed."),
        Chunk("secrets", "security-runbook.md",
            "Secrets must never be stored in source control or in tool arguments. The vault is the only supported secret store."),
        Chunk("severity", "security-runbook.md",
            "Incident severity definitions: SEV-1 is a customer-facing outage, SEV-2 is degraded service, SEV-3 is a minor issue and SEV-4 is a request."),
        Chunk("oncall", "security-runbook.md",
            "SEV-1 escalation pages the on-call engineer immediately and opens a war room; the incident commander is the database on-call until relieved."),
        Chunk("vpn", "onboarding.md",
            "New laptops connect through the corporate VPN. Install the VPN profile before the first sign-in and enroll the device in the MDM."),
        Chunk("travel", "travel-policy.md",
            "Travel expenses are reimbursed up to the receipt limit. Submit receipts within thirty days; missing receipts are not reimbursed.")
    ];

    public static IReadOnlyList<RetrievalQuery> Queries { get; } =
    [
        new("payments 503 settlement queue depth", [Ids["queue"]]),
        new("settlement backlog consumer scaling", [Ids["backlog"]]),
        new("restart payments API approval", [Ids["restart"]]),
        new("database replication lag alert", [Ids["replication"]]),
        new("manual failover replica on-call", [Ids["failover"]]),
        new("rotate API key secrets vault", [Ids["key-rotation"]]),
        new("SEV-1 escalation war room", [Ids["oncall"]]),
        new("travel receipt limit reimbursement", [Ids["travel"]])
    ];

    private static CorpusChunk Chunk(string key, string document, string text) =>
        new(Ids[key], document, text);
}

public sealed record RetrievalQuery(string Text, IReadOnlySet<Guid> Relevant)
{
    public RetrievalQuery(string text, Guid[] relevant) : this(text, relevant.ToHashSet()) { }
}
