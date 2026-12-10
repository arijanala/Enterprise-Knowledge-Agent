using System.Net;
using System.Net.Http.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure.Integrations;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class CrossEncoderRerankerTests
{
    private static readonly Guid First = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private static readonly Guid Second = Guid.Parse("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");

    [Fact]
    public async Task UsesTheCrossEncoderScoreOrder()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new[] { new { index = 0, score = 0.10 }, new { index = 1, score = 0.95 } })
        });
        var reranker = Create(handler, "tei");

        var result = await reranker.RerankAsync("retention period", Candidates(), 2, default);

        Assert.Equal(Second, result[0].DocumentId);
        Assert.Equal(0.95, result[0].Score);
        var request = Assert.Single(handler.Bodies);
        Assert.Contains("retention period", request);
    }

    [Fact]
    public async Task FallsBackToBm25WhenTheServiceFails()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var reranker = Create(handler, "tei");

        var result = await reranker.RerankAsync("retention period", Candidates(), 2, default);

        // BM25 promotes the passage that actually contains the query terms.
        Assert.Equal(Second, result[0].DocumentId);
    }

    private static CrossEncoderRerankerHarness Create(StubHandler handler, string provider)
    {
        var options = Options.Create(new RerankingOptions { Provider = provider, MaxCandidates = 25 });
        var local = new Bm25ChunkReranker(Options.Create(new RetrievalOptions()));
        var reranker = new TeiCrossEncoderReranker(new StubFactory(handler), local, options,
            NullLogger<TeiCrossEncoderReranker>.Instance);
        return new CrossEncoderRerankerHarness(reranker);
    }

    private static RetrievedChunk[] Candidates() =>
    [
        new(First, "benefits.md", "An overview of employee benefits and travel.", 0.99),
        new(Second, "retention.md", "The contract termination retention period is thirty days.", 0.65)
    ];

    private sealed class CrossEncoderRerankerHarness(TeiCrossEncoderReranker reranker)
    {
        public Task<IReadOnlyList<RetrievedChunk>> RerankAsync(
            string question, IReadOnlyList<RetrievedChunk> candidates, int limit, CancellationToken ct) =>
            reranker.RerankAsync(question, candidates, limit, ct);
    }

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            return respond(request);
        }
    }

    private sealed class StubFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false)
        {
            BaseAddress = new Uri("http://reranker.local/")
        };
    }
}
