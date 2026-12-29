using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace KnowledgeAgent.IntegrationTests;

public sealed class OutboxDispatcherTests
{
    private static OutboxMessage Message(OutboxMessageType type, object payload) =>
        new(Guid.NewGuid(), type, JsonSerializer.Serialize(payload, OutboxJson.Options), 0, DateTimeOffset.UtcNow);

    private static InMemoryDocumentRepository Repository() => new(TimeProvider.System);

    [Fact]
    public async Task AclMessageUpdatesVectorStore()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, Repository(), NullLogger<OutboxDispatcher>.Instance);
        var documentId = Guid.NewGuid();
        var grants = new[] { new DocumentGrant(documentId, PrincipalType.Group, "engineering", PermissionLevel.Read) };

        await dispatcher.DispatchAsync(
            Message(OutboxMessageType.DocumentAclUpdated, new DocumentAclPayload("tenant-a", documentId, grants)), default);

        var update = Assert.Single(vector.AclUpdates);
        Assert.Equal("tenant-a", update.TenantId);
        Assert.Equal(documentId, update.DocumentId);
        Assert.Contains(update.Grants, g => g.PrincipalId == "engineering");
        Assert.Empty(vector.Deletes);
    }

    [Fact]
    public async Task DeleteMessageRemovesVectorPoints()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, Repository(), NullLogger<OutboxDispatcher>.Instance);
        var documentId = Guid.NewGuid();

        await dispatcher.DispatchAsync(
            Message(OutboxMessageType.DocumentDeleted, new DocumentDeletedPayload("tenant-a", documentId)), default);

        var deleted = Assert.Single(vector.Deletes);
        Assert.Equal(("tenant-a", documentId), deleted);
        Assert.Empty(vector.AclUpdates);
    }

    [Fact]
    public async Task MalformedPayloadFailsWithoutCallingTheVectorStore()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, Repository(), NullLogger<OutboxDispatcher>.Instance);
        var malformed = new OutboxMessage(Guid.NewGuid(), OutboxMessageType.DocumentAclUpdated, "not-json", 0, DateTimeOffset.UtcNow);

        await Assert.ThrowsAnyAsync<JsonException>(() => dispatcher.DispatchAsync(malformed, default));
        Assert.Empty(vector.AclUpdates);
    }

    [Fact]
    public async Task UnknownMessageTypeFailsClosed()
    {
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, Repository(), NullLogger<OutboxDispatcher>.Instance);
        var unknown = new OutboxMessage(Guid.NewGuid(), (OutboxMessageType)999, "{}", 0, DateTimeOffset.UtcNow);

        await Assert.ThrowsAsync<InvalidOperationException>(() => dispatcher.DispatchAsync(unknown, default));
        Assert.Empty(vector.AclUpdates);
        Assert.Empty(vector.Deletes);
    }

    [Fact]
    public async Task CleanupMessageDeletesVectorsForDocumentsThatAreNotReady()
    {
        var repository = Repository();
        var documentId = Guid.NewGuid();
        var failed = new DocumentRecord(documentId, "tenant-a", "policy.md", "HR", "key", DocumentState.Failed,
            DateTimeOffset.UtcNow, "text/markdown", 10, "hash");
        await repository.SaveAsync(failed, default);
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, repository, NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync(Message(OutboxMessageType.DocumentVectorsCleanup,
            new DocumentVectorCleanupPayload("tenant-a", documentId)), default);

        Assert.Equal(("tenant-a", documentId), Assert.Single(vector.Deletes));
    }

    [Fact]
    public async Task CleanupMessageSkipsADocumentThatBecameReadyAgainAndDeletesAMissingOne()
    {
        var repository = Repository();
        var readyId = Guid.NewGuid();
        var missingId = Guid.NewGuid();
        await repository.SaveAsync(new DocumentRecord(readyId, "tenant-a", "policy.md", "HR", "key",
            DocumentState.Ready, DateTimeOffset.UtcNow, "text/markdown", 10, "hash"), default);
        var vector = new RecordingVectorStore();
        var dispatcher = new OutboxDispatcher(vector, vector, repository, NullLogger<OutboxDispatcher>.Instance);

        await dispatcher.DispatchAsync(Message(OutboxMessageType.DocumentVectorsCleanup,
            new DocumentVectorCleanupPayload("tenant-a", readyId)), default);
        Assert.Empty(vector.Deletes);

        await dispatcher.DispatchAsync(Message(OutboxMessageType.DocumentVectorsCleanup,
            new DocumentVectorCleanupPayload("tenant-a", missingId)), default);
        Assert.Equal(("tenant-a", missingId), Assert.Single(vector.Deletes));
    }
}
