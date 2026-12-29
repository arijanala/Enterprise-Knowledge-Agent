using System.Text;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.IntegrationTests;

public sealed class IngestionPipelineTests
{
    private static IngestionOptions IngestionOptions() => new()
    {
        ChunkSizeChars = 120,
        ChunkOverlapChars = 20,
        MaxChunksPerDocument = 100,
        EmbeddingConcurrency = 2,
        MaxAttempts = 5,
        RetryDelaySeconds = 30,
        AllowedExtensions = [".pdf", ".docx", ".txt", ".md"]
    };

    [Fact]
    public async Task UploadClaimIngestTransitionsToReady()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore();
        var embeddings = new FakeEmbeddingClient();
        var options = Options.Create(IngestionOptions());
        var uploader = new DocumentUploadService(repository, storage, TimeProvider.System, options, NullLogger<DocumentUploadService>.Instance);
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), embeddings, vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);

        var bytes = Encoding.UTF8.GetBytes("# Vacation policy\n\nEmployees receive 25 vacation days each year.");
        using var content = new MemoryStream(bytes);
        var uploaded = await uploader.UploadAsync("tenant-a", "vacation.md", "HR", "text/markdown", content, bytes.Length, default);

        Assert.True(uploaded.Created);
        Assert.Equal(DocumentState.Pending, uploaded.Document.State);

        var claimed = await repository.ClaimPendingAsync(10, default);
        Assert.Single(claimed);
        Assert.Equal(DocumentState.Processing, claimed[0].State);
        Assert.Equal(1, claimed[0].Attempts);

        await handler.IngestAsync(claimed[0], default);

        var stored = await repository.GetAsync(uploaded.Document.Id, "tenant-a", default);
        Assert.NotNull(stored);
        Assert.Equal(DocumentState.Ready, stored!.State);
        Assert.Null(stored.FailureReason);
        Assert.Single(vector.Upserts);
        var upsert = vector.Upserts[0];
        Assert.Equal(uploaded.Document.Id, upsert.Document.Id);
        Assert.NotEmpty(upsert.Chunks);
        Assert.Equal(upsert.Chunks.Count, embeddings.Calls);
    }

    [Fact]
    public async Task OversizedStoredDocumentFailsBeforeStorageIsOpened()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore();
        var options = Options.Create(IngestionOptions());
        options.Value.MaxFileBytes = 10;
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), new FakeEmbeddingClient(), vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);
        var document = new DocumentRecord(
            Guid.NewGuid(), "tenant-a", "policy.md", "HR", "tenant-a/x/policy.md", DocumentState.Processing,
            DateTimeOffset.UtcNow, "text/markdown", 11, "hash");
        storage.Files[document.StorageKey] = Encoding.UTF8.GetBytes("oversized");
        await repository.SaveAsync(document, default);

        var error = await Assert.ThrowsAsync<DocumentValidationException>(() => handler.IngestAsync(document, default));

        Assert.Contains("limit", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, storage.OpenCalls);
        var failed = await repository.GetAsync(document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Failed, failed!.State);
        Assert.Contains("DocumentValidationException", failed.FailureReason);
        Assert.Empty(vector.Upserts);
    }

    [Fact]
    public async Task FailedUpsertQueuesCleanupAndARetryReachesReadyWithoutLosingVectorsToCleanup()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore { UpsertFailure = new InvalidOperationException("qdrant unavailable") };
        var options = Options.Create(IngestionOptions());
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), new FakeEmbeddingClient(), vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);
        var bytes = Encoding.UTF8.GetBytes("retry policy content");
        using var content = new MemoryStream(bytes);
        var uploader = new DocumentUploadService(repository, storage, TimeProvider.System, options, NullLogger<DocumentUploadService>.Instance);
        var uploaded = await uploader.UploadAsync("tenant-a", "policy.md", "HR", "text/markdown", content, bytes.Length, default);

        var firstAttempt = (await repository.ClaimPendingAsync(10, default)).Single();
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.IngestAsync(firstAttempt, default));
        var failed = await repository.GetAsync(uploaded.Document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Failed, failed!.State);
        Assert.Equal(("tenant-a", uploaded.Document.Id), Assert.Single(repository.VectorCleanups));

        // The worker requeues the failed row and a later attempt succeeds.
        vector.UpsertFailure = null;
        await repository.RequeueFailedAsync(DateTimeOffset.UtcNow.AddMinutes(1), 5, default);
        var retry = (await repository.ClaimPendingAsync(10, default)).Single();
        await handler.IngestAsync(retry, default);
        var ready = await repository.GetAsync(uploaded.Document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Ready, ready!.State);

        // The durable cleanup from the failed attempt must not delete the Ready document's vectors.
        var dispatcher = new OutboxDispatcher(vector, vector, repository, NullLogger<OutboxDispatcher>.Instance);
        var cleanup = new OutboxMessage(Guid.NewGuid(), OutboxMessageType.DocumentVectorsCleanup,
            System.Text.Json.JsonSerializer.Serialize(new DocumentVectorCleanupPayload("tenant-a", uploaded.Document.Id), OutboxJson.Options),
            0, DateTimeOffset.UtcNow);
        await dispatcher.DispatchAsync(cleanup, default);
        Assert.Empty(vector.Deletes);
    }

    [Fact]
    public async Task TransitionFailureAfterUpsertQueuesCleanupForAFailedDocument()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore();
        var options = Options.Create(IngestionOptions());
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), new FakeEmbeddingClient(), vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);
        var bytes = Encoding.UTF8.GetBytes("transition failure content");
        var document = new DocumentRecord(Guid.NewGuid(), "tenant-a", "policy.md", "HR", "tenant-a/x/policy.md",
            DocumentState.Processing, DateTimeOffset.UtcNow, "text/markdown", bytes.Length, "hash", Attempts: 1);
        storage.Files[document.StorageKey] = bytes;
        await repository.SaveAsync(document, default);

        // Simulate the document becoming Failed after Qdrant accepted the vectors but before the
        // PostgreSQL transition to Ready committed.
        vector.AfterUpsertAsync = async record =>
        {
            await repository.TryTransitionStateAsync(record.Id, record.TenantId,
                DocumentState.Processing, record.Attempts, DocumentState.Failed, "simulated crash", default);
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.IngestAsync(document, default));

        var stored = await repository.GetAsync(document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Failed, stored!.State);
        Assert.Equal(("tenant-a", document.Id), Assert.Single(repository.VectorCleanups));
        var dispatcher = new OutboxDispatcher(vector, vector, repository, NullLogger<OutboxDispatcher>.Instance);
        await dispatcher.DispatchAsync(new OutboxMessage(Guid.NewGuid(), OutboxMessageType.DocumentVectorsCleanup,
            System.Text.Json.JsonSerializer.Serialize(new DocumentVectorCleanupPayload("tenant-a", document.Id), OutboxJson.Options),
            0, DateTimeOffset.UtcNow), default);
        Assert.Equal(("tenant-a", document.Id), Assert.Single(vector.Deletes));
    }

    [Fact]
    public async Task DuplicateUploadReturnsExistingDocument()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var options = Options.Create(IngestionOptions());
        var uploader = new DocumentUploadService(repository, storage, TimeProvider.System, options, NullLogger<DocumentUploadService>.Instance);
        var bytes = Encoding.UTF8.GetBytes("duplicate content");

        using var first = new MemoryStream(bytes);
        var firstResult = await uploader.UploadAsync("tenant-a", "policy.md", "HR", "text/markdown", first, bytes.Length, default);
        using var second = new MemoryStream(bytes);
        var secondResult = await uploader.UploadAsync("tenant-a", "policy.md", "HR", "text/markdown", second, bytes.Length, default);

        Assert.True(firstResult.Created);
        Assert.False(secondResult.Created);
        Assert.Equal(firstResult.Document.Id, secondResult.Document.Id);
        Assert.Single(storage.Files);
    }

    [Fact]
    public async Task UnsupportedExtensionIsRejected()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var uploader = new DocumentUploadService(
            repository, new InMemoryStorage(), TimeProvider.System, Options.Create(IngestionOptions()),
            NullLogger<DocumentUploadService>.Instance);
        using var content = new MemoryStream(Encoding.UTF8.GetBytes("MZ"));

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            uploader.UploadAsync("tenant-a", "malware.exe", "General", null, content, 2, default));
    }

    [Fact]
    public async Task IngestionFailureMarksFailedAndRequeueRestoresPending()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var storage = new InMemoryStorage();
        var vector = new RecordingVectorStore();
        var options = Options.Create(IngestionOptions());
        var handler = new DocumentIngestionHandler(
            repository, storage, new DocumentTextExtractor(), new TextChunker(options), new FakeEmbeddingClient(), vector, options,
            NullLogger<DocumentIngestionHandler>.Instance);

        var document = new DocumentRecord(
            Guid.NewGuid(), "tenant-a", "policy.csv", "HR", "tenant-a/x/policy.csv", DocumentState.Processing,
            DateTimeOffset.UtcNow, "text/csv", 5, "hash");
        storage.Files[document.StorageKey] = Encoding.UTF8.GetBytes("a,b");
        await repository.SaveAsync(document, default);

        await Assert.ThrowsAsync<DocumentValidationException>(() => handler.IngestAsync(document, default));

        var failed = await repository.GetAsync(document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Failed, failed!.State);
        Assert.Contains("DocumentValidationException", failed.FailureReason);
        Assert.Empty(vector.Upserts);

        await repository.RequeueFailedAsync(DateTimeOffset.UtcNow.AddMinutes(1), 5, default);

        var requeued = await repository.GetAsync(document.Id, "tenant-a", default);
        Assert.Equal(DocumentState.Pending, requeued!.State);
        Assert.Null(requeued.FailureReason);
    }

    [Fact]
    public async Task LocalStorageRoundTripsAndRejectsTraversal()
    {
        var root = Path.Combine(Path.GetTempPath(), "knowledge-agent-storage-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var storage = new LocalFileDocumentStorage(
                Options.Create(new StorageOptions { RootPath = root }),
                new FakeHostEnvironment(root),
                NullLogger<LocalFileDocumentStorage>.Instance);

            var bytes = Encoding.UTF8.GetBytes("stored content");
            using var content = new MemoryStream(bytes);
            var key = await storage.SaveAsync("tenant-a", Guid.NewGuid(), "policy.md", content, default);

            Assert.DoesNotContain("..", key);
            await using var read = await storage.OpenReadAsync(key, default);
            using var reader = new StreamReader(read);
            Assert.Equal("stored content", await reader.ReadToEndAsync());

            await Assert.ThrowsAsync<ResourceNotFoundException>(() => storage.OpenReadAsync("../outside.txt", default));
            await Assert.ThrowsAsync<ResourceNotFoundException>(() => storage.OpenReadAsync(Path.Combine(root, "absolute.txt"), default));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task TextExtractorReadsMarkdownTextAndDocx()
    {
        var extractor = new DocumentTextExtractor();

        await using (var markdown = new MemoryStream(Encoding.UTF8.GetBytes("# Heading\n\nMarkdown body.")))
        {
            var text = await extractor.ExtractAsync(markdown, "policy.md", default);
            Assert.Contains("Heading", text);
            Assert.Contains("Markdown body", text);
        }

        await using (var plain = new MemoryStream(Encoding.UTF8.GetBytes("Plain text body.")))
        {
            var text = await extractor.ExtractAsync(plain, "policy.txt", default);
            Assert.Contains("Plain text body", text);
        }

        using var docxStream = new MemoryStream();
        using (var docx = WordprocessingDocument.Create(docxStream, WordprocessingDocumentType.Document))
        {
            var main = docx.AddMainDocumentPart();
            main.Document = new Document(new Body(new Paragraph(new Run(new Text("DOCX policy text.")))));
            main.Document.Save();
        }
        docxStream.Position = 0;

        var docxText = await extractor.ExtractAsync(docxStream, "policy.docx", default);
        Assert.Contains("DOCX policy text", docxText);

        Assert.True(extractor.Supports("policy.pdf"));
        Assert.False(extractor.Supports("policy.csv"));
    }
}
