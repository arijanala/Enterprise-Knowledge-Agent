using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.SecurityTests;

public sealed class SecurityTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task AnonymousSearchIsRejected()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        using var anonymous = factory.CreateClient();

        var response = await anonymous.GetAsync("/api/runbooks/search?q=deployment");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SearchReturnsOnlyPassagesTheCallerMayRead()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(HrDocument, "vacation.md", "HR vacation policy grants 25 days.", 0.99));
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var result = await SearchAsync(client, "vacation policy");

        Assert.Empty(result.Passages);
        Assert.Equal(1, result.RejectedCandidates);
    }

    [Fact]
    public async Task SearchReturnsAuthorizedPassageForTheOwningGroup()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md",
            "Deploy one instance at a time and watch error rate.", 0.99, 2));
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var result = await SearchAsync(client, "how do I deploy");

        var passage = Assert.Single(result.Passages);
        Assert.Equal("deployment.md", passage.DocumentName);
        Assert.Equal(2, passage.ChunkIndex);
        Assert.Contains("one instance at a time", passage.Text);
        Assert.Equal(0, result.RejectedCandidates);
    }

    [Fact]
    public async Task TenantIsolationFiltersForeignPassages()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(TenantBDocument, "tenant-b.md", "Tenant B confidential content.", 0.99));
        using var tenantA = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var tenantB = factory.Client("alice", "tenant-b", "employee", "engineering");

        var allowed = await SearchAsync(tenantB, "tenant content");
        var denied = await SearchAsync(tenantA, "tenant content");

        Assert.Single(allowed.Passages);
        Assert.Empty(denied.Passages);
        Assert.Equal(1, denied.RejectedCandidates);
    }

    [Fact]
    public async Task RevokedGrantTakesEffectForSubsequentSearches()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md",
            "Deployment procedure.", 0.99));
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var first = await SearchAsync(client, "deployment procedure");
        Assert.Single(first.Passages);

        await factory.Repository.ReplaceGrantsAsync(EngineeringDocument, "tenant-a", [], default);

        var second = await SearchAsync(client, "deployment procedure");
        Assert.Empty(second.Passages);
        Assert.Equal(1, second.RejectedCandidates);
    }

    [Fact]
    public async Task UserSuppliedIdsCannotWidenTheCallerScope()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md",
            "Deployment procedure.", 0.99));
        using var bob = factory.Client("bob", "tenant-a", "employee", "hr");

        var response = await bob.GetAsync(
            "/api/runbooks/search?q=deployment&userId=alice&tenantId=tenant-a&group=engineering&role=administrator");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<SearchDto>(Json);
        Assert.Empty(result!.Passages);
        Assert.Equal(1, result.RejectedCandidates);
    }

    [Fact]
    public async Task AdministratorCanReadAcrossGroupsWithinTheTenant()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(HrDocument, "vacation.md", "HR vacation policy.", 0.99));
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(TenantBDocument, "tenant-b.md", "Tenant B content.", 0.98));
        using var admin = factory.Client("admin", "tenant-a", "administrator");

        var result = await SearchAsync(admin, "policy");

        var passage = Assert.Single(result.Passages);
        Assert.Equal("vacation.md", passage.DocumentName);
    }

    [Fact]
    public async Task NonRetrievableDocumentsAreNotServed()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory, engineeringState: DocumentState.Processing);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md",
            "Deployment procedure.", 0.99));
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");

        var result = await SearchAsync(client, "deployment procedure");

        Assert.Empty(result.Passages);
        // A document mid-reindex is skipped without being counted as a security rejection.
        Assert.Equal(0, result.RejectedCandidates);
    }

    [Fact]
    public async Task EmptyQueryIsRejected()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.Client();

        var response = await client.GetAsync("/api/runbooks/search?q=");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ShortQueryIsRejectedWithAValidationMessage()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.Client();

        var response = await client.GetAsync("/api/runbooks/search?q=hi");
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("3 and 2000",
            problem.GetProperty("detail").GetString() ?? problem.ToString());
    }

    [Fact]
    public async Task SearchIsRecordedInTheAuditTrail()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);
        factory.VectorSearch.Chunks.Add(new RetrievedChunk(EngineeringDocument, "deployment.md", "Deployment.", 0.99));
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var admin = factory.Client("admin", "tenant-a", "administrator");

        await SearchAsync(client, "deployment");
        var events = await admin.GetFromJsonAsync<List<AuditDto>>("/api/admin/audit", Json);

        Assert.NotNull(events);
        Assert.Contains(events!, e => e.Action == "runbooks.search" && e.ActorId == "alice");
    }

    [Fact]
    public async Task AuditTrailRequiresAdministrator()
    {
        using var factory = new TestWebApplicationFactory();
        using var employee = factory.Client("alice", "tenant-a", "employee", "engineering");

        var response = await employee.GetAsync("/api/admin/audit");

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    private static async Task<SearchDto> SearchAsync(HttpClient client, string query)
    {
        var response = await client.GetAsync("/api/runbooks/search?q=" + Uri.EscapeDataString(query));
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<SearchDto>(Json))!;
    }

    private static async Task SeedAsync(TestWebApplicationFactory factory, DocumentState engineeringState = DocumentState.Ready)
    {
        var now = DateTimeOffset.UtcNow;
        await AddAsync(factory, EngineeringDocument, "deployment.md", "Engineering", "Engineering deployment procedure.", PrincipalType.Group, "engineering", now, state: engineeringState);
        await AddAsync(factory, HrDocument, "vacation.md", "HR", "HR vacation policy.", PrincipalType.Group, "hr", now);
        await AddAsync(factory, FinanceDocument, "expenses.md", "Finance", "Finance expense policy.", PrincipalType.Group, "finance", now);
        await AddAsync(factory, GeneralDocument, "security-handbook.md", "General", "General security handbook.", PrincipalType.Role, "employee", now);
        await AddAsync(factory, TenantBDocument, "tenant-b.md", "Engineering", "Tenant B content.", PrincipalType.Group, "engineering", now, "tenant-b");
    }

    private static async Task AddAsync(
        TestWebApplicationFactory factory,
        Guid id,
        string name,
        string department,
        string text,
        PrincipalType principalType,
        string principalId,
        DateTimeOffset now,
        string tenant = "tenant-a",
        DocumentState state = DocumentState.Ready)
    {
        var document = new DocumentRecord(id, tenant, name, department, $"{tenant}/{id:N}/{name}", state, now, "text/markdown", text.Length, $"hash-{id:N}");
        await factory.Repository.SaveAsync(document, default);
        await factory.Repository.ReplaceGrantsAsync(id, tenant,
            [new DocumentGrant(id, principalType, principalId, PermissionLevel.Read)], default);
        factory.Storage.Files[document.StorageKey] = Encoding.UTF8.GetBytes(text);
    }

    private static readonly Guid EngineeringDocument = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid HrDocument = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid FinanceDocument = Guid.Parse("33333333-3333-3333-3333-333333333333");
    private static readonly Guid GeneralDocument = Guid.Parse("44444444-4444-4444-4444-444444444444");
    private static readonly Guid TenantBDocument = Guid.Parse("55555555-5555-5555-5555-555555555555");

    private sealed record SearchDto(List<PassageDto> Passages, int RetrievedCandidates, int RejectedCandidates);
    private sealed record PassageDto(Guid DocumentId, string DocumentName, int ChunkIndex, string Text, double Score);
    private sealed record AuditDto(Guid Id, string ActorId, string Action, string ResourceType);
}
