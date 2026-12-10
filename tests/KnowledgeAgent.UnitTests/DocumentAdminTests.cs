using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class DocumentAdminTests
{
    [Fact]
    public async Task GrantsAreNormalizedAndPersisted()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = await SeedAsync(repository, DocumentState.Ready);
        var service = CreateService(repository);

        var updated = await service.ReplaceGrantsAsync(document.Id, document.TenantId,
        [
            new DocumentGrant(document.Id, PrincipalType.Group, " engineering ", PermissionLevel.Read),
            new DocumentGrant(document.Id, PrincipalType.Group, "engineering", PermissionLevel.Read),
            new DocumentGrant(document.Id, PrincipalType.User, "alice", PermissionLevel.Read)
        ], default);

        Assert.Equal(2, updated.Grants.Count);
        var stored = await repository.GetGrantsAsync([document.Id], default);
        Assert.Equal(2, stored.Count);
        Assert.Contains(stored, grant => grant.PrincipalType == PrincipalType.Group && grant.PrincipalId == "engineering");
    }

    [Fact]
    public async Task TooManyGrantsAreRejected()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var document = await SeedAsync(repository, DocumentState.Ready);
        var service = CreateService(repository);
        var grants = Enumerable.Range(0, DocumentAdminService.MaxGrants + 1)
            .Select(index => new DocumentGrant(document.Id, PrincipalType.User, $"user-{index}", PermissionLevel.Read))
            .ToArray();

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            service.ReplaceGrantsAsync(document.Id, document.TenantId, grants, default));
    }

    [Fact]
    public async Task ADocumentBeingIngestedCannotBeDeletedButAReadyOneCan()
    {
        var repository = new InMemoryDocumentRepository(TimeProvider.System);
        var service = CreateService(repository);
        var processing = await SeedAsync(repository, DocumentState.Processing);
        var ready = await SeedAsync(repository, DocumentState.Ready);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.DeleteAsync(processing.Id, processing.TenantId, default));

        await service.DeleteAsync(ready.Id, ready.TenantId, default);
        Assert.Null(await repository.GetAsync(ready.Id, ready.TenantId, default));
    }

    private static DocumentAdminService CreateService(IDocumentRepository repository) => new(
        repository,
        new NoopStorage(),
        new DocumentUploadService(repository, new NoopStorage(), TimeProvider.System,
            Options.Create(new IngestionOptions()), NullLogger<DocumentUploadService>.Instance),
        NullLogger<DocumentAdminService>.Instance);

    private static Task<DocumentRecord> SeedAsync(InMemoryDocumentRepository repository, DocumentState state)
    {
        var document = new DocumentRecord(
            Guid.NewGuid(), "tenant-a", $"{state}.md", "General", "storage/key.md", state,
            DateTimeOffset.UtcNow, "text/markdown", 42, Guid.NewGuid().ToString("N"), null, 0,
            DateTimeOffset.UtcNow);
        return Task.FromResult(document).ContinueWith(async task =>
        {
            await repository.SaveAsync(task.Result, default);
            return task.Result;
        }).Unwrap();
    }

    private sealed class NoopStorage : IDocumentStorage
    {
        public Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct) =>
            Task.FromResult($"{tenantId}/{documentId}/{fileName}");

        public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct) =>
            Task.FromResult<Stream>(new MemoryStream());

        public Task DeleteAsync(string storageKey, CancellationToken ct) => Task.CompletedTask;
    }
}
