using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Runbooks;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class RunbookSearchTests
{
    [Fact]
    public async Task ExcludesPassagesTheCallerMayNotRead()
    {
        var documents = new InMemoryDocumentRepository(TimeProvider.System);
        var (hr, engineering) = await SeedAsync(documents);
        var search = Create(documents, Options.Create(new RetrievalOptions { Rerank = false }),
            Chunk(hr, "vacation.md", "HR vacation policy."),
            Chunk(engineering, "deployment.md", "Deployment procedure."));

        var result = await search.SearchAsync("policy", EmployeeScope("engineering"), null, default);

        var passage = Assert.Single(result.Passages);
        Assert.Equal("deployment.md", passage.DocumentName);
        Assert.Equal(1, result.RejectedCandidates);
    }

    [Fact]
    public async Task NullAndShortQueriesAreRejected()
    {
        var documents = new InMemoryDocumentRepository(TimeProvider.System);
        var search = Create(documents, Options.Create(new RetrievalOptions()), []);

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            search.SearchAsync("hi", EmployeeScope("engineering"), null, default));
        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            search.SearchAsync(new string('x', RunbookSearch.MaxQueryLength + 1), EmployeeScope("engineering"), null, default));
    }

    [Fact]
    public async Task ResultCountIsClampedToTheConfiguredMaximum()
    {
        var documents = new InMemoryDocumentRepository(TimeProvider.System);
        var (hr, engineering) = await SeedAsync(documents);
        var chunks = Enumerable.Range(0, 40)
            .Select(index => Chunk(engineering, "deployment.md", $"Step {index} of the deployment procedure.", index))
            .ToArray();
        var search = Create(documents, Options.Create(new RetrievalOptions
        {
            Rerank = false,
            DefaultLimit = 5,
            MaxLimit = 10
        }), chunks);

        var result = await search.SearchAsync("deployment procedure", EmployeeScope("engineering"), limit: 500, default);

        Assert.Equal(10, result.Passages.Count);
        Assert.Equal(40, result.RetrievedCandidates);
        Assert.DoesNotContain(result.Passages, passage => passage.DocumentId == hr);
    }

    private static RunbookSearch Create(
        IDocumentRepository documents, IOptions<RetrievalOptions> options, params RetrievedChunk[] chunks) =>
        new(new FixedVectorSearch(chunks), documents, new Bm25ChunkReranker(options),
            options, NullLogger<RunbookSearch>.Instance);

    private static async Task<(Guid Hr, Guid Engineering)> SeedAsync(IDocumentRepository documents)
    {
        var hr = Guid.NewGuid();
        var engineering = Guid.NewGuid();
        await AddAsync(documents, hr, "vacation.md", PrincipalType.Group, "hr");
        await AddAsync(documents, engineering, "deployment.md", PrincipalType.Group, "engineering");
        return (hr, engineering);
    }

    private static async Task AddAsync(IDocumentRepository documents, Guid id, string name,
        PrincipalType type, string principalId)
    {
        var document = new DocumentRecord(id, "tenant-a", name, "General", $"tenant-a/{id:N}/{name}",
            DocumentState.Ready, DateTimeOffset.UtcNow, "text/markdown", 10, $"hash-{id:N}");
        await documents.SaveAsync(document, default);
        await documents.ReplaceGrantsAsync(id, "tenant-a",
            [new DocumentGrant(id, type, principalId, PermissionLevel.Read)], default);
    }

    private static RetrievedChunk Chunk(Guid documentId, string name, string text, int index = 0) =>
        new(documentId, name, text, 0.9, index);

    private static AccessScope EmployeeScope(string group) =>
        new("tenant-a", new HashSet<string> { "alice" }, new HashSet<string> { group },
            new HashSet<string> { "employee" }, false);

    private sealed class FixedVectorSearch(params RetrievedChunk[] chunks) : IVectorSearch
    {
        public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<RetrievedChunk>>(chunks.Take(limit).ToArray());
    }
}
