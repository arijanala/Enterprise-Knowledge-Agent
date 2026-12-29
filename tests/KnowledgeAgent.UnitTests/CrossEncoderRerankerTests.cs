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

    [Fact]
    public async Task FallsBackToBm25WhenTheResponseIsOversizedWithoutAContentLength()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new NoLengthContent(IntegrationLimits.MaxResponseBytes + 1)
        });
        var reranker = Create(handler, "tei");

        var result = await reranker.RerankAsync("retention period", Candidates(), 2, default);

        Assert.Equal(Second, result[0].DocumentId);
        // The content never declares a length, so the cap had to be enforced on the stream.
        Assert.IsType<NoLengthContent>(handler.LastResponse!.Content);
    }

    [Fact]
    public async Task FallsBackToBm25WhenTheResponseIsOversizedWithAContentLength()
    {
        var body = new string('a', IntegrationLimits.MaxResponseBytes + 1);
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(body)
        });
        var reranker = Create(handler, "tei");

        var result = await reranker.RerankAsync("retention period", Candidates(), 2, default);

        Assert.Equal(Second, result[0].DocumentId);
    }

    [Fact]
    public async Task FallsBackToBm25WhenTheResponseIsMalformed()
    {
        var handler = new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("not-json", System.Text.Encoding.UTF8, "application/json")
        });
        var reranker = Create(handler, "tei");

        var result = await reranker.RerankAsync("retention period", Candidates(), 2, default);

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
        public HttpResponseMessage? LastResponse { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Content is not null) Bodies.Add(await request.Content.ReadAsStringAsync(ct));
            LastResponse = respond(request);
            return LastResponse;
        }
    }

    /// <summary>Writes bytes lazily and never declares a length, so no Content-Length is sent.</summary>
    private sealed class NoLengthContent(long length) : HttpContent
    {
        protected override bool TryComputeLength(out long computedLength)
        {
            computedLength = 0;
            return false;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var chunk = new byte[8192];
            Array.Fill(chunk, (byte)'a');
            var remaining = length;
            while (remaining > 0)
            {
                var take = (int)Math.Min(chunk.Length, remaining);
                await stream.WriteAsync(chunk.AsMemory(0, take));
                remaining -= take;
            }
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
