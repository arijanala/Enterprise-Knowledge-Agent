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

    [Fact]
    public async Task OpenIncidentsAreReadableByEmployeesAndScopedToTheirTenant()
    {
        using var factory = new TestWebApplicationFactory();
        var now = DateTimeOffset.UtcNow;
        await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2", "503s for a subset of merchants", "alice", now, default);
        await factory.Tickets.CreateAsync("tenant-a", "search-api", "SEV-4", "slow dashboard", "bob", now, default);
        await factory.Tickets.CreateAsync("tenant-b", "payments-api", "SEV-1", "tenant B outage", "alice", now, default);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/incidents")).StatusCode);

        using var client = factory.Client("bob", "tenant-a", "employee", "hr");
        var all = await client.GetFromJsonAsync<IncidentListDto>("/api/incidents", Json);

        Assert.Equal("local", all!.Source);
        Assert.Equal(2, all.Tickets.Count);
        Assert.DoesNotContain(all.Tickets, ticket => ticket.Summary == "tenant B outage");

        var filtered = await client.GetFromJsonAsync<IncidentListDto>("/api/incidents?service=payments-api", Json);

        var ticket = Assert.Single(filtered!.Tickets);
        Assert.Equal("SEV-2", ticket.Severity);
        Assert.Equal("alice", ticket.CreatedBy);
    }

    [Fact]
    public async Task AccessCheckExplainsWhyAReaderIsDeniedOrAllowed()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);

        using var employee = factory.Client("alice", "tenant-a", "employee", "engineering");
        var forbidden = await employee.GetAsync($"/api/admin/documents/{EngineeringDocument}/access?subject=user-bob");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var denied = await admin.GetFromJsonAsync<AccessCheckView>(
            $"/api/admin/documents/{EngineeringDocument}/access?subject=user-bob&groups=hr&roles=employee", Json);

        Assert.False(denied!.Allowed);
        Assert.Equal("Ready", denied.DocumentState);
        Assert.True(denied.Retrievable);
        Assert.Contains(denied.Grants, grant =>
            grant.PrincipalId == "engineering" && !grant.MatchesPrincipal && !grant.Counts);

        var allowed = await admin.GetFromJsonAsync<AccessCheckView>(
            $"/api/admin/documents/{EngineeringDocument}/access?subject=user-alice&groups=engineering", Json);

        Assert.True(allowed!.Allowed);
        Assert.Contains("group 'engineering'", allowed.Reason);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.GetAsync($"/api/admin/documents/{EngineeringDocument}/access")).StatusCode);

        using var otherTenant = factory.Client("admin", "tenant-b", "administrator");
        Assert.Equal(HttpStatusCode.NotFound, (await otherTenant.GetAsync(
            $"/api/admin/documents/{EngineeringDocument}/access?subject=user-bob")).StatusCode);
    }

    [Fact]
    public async Task KnownPrincipalsCanBeListedForTheAccessExplainer()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);

        using var employee = factory.Client("alice", "tenant-a", "employee", "engineering");
        Assert.Equal(HttpStatusCode.Forbidden,
            (await employee.GetAsync("/api/admin/principals")).StatusCode);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var principals = await admin.GetFromJsonAsync<List<PrincipalView>>("/api/admin/principals", Json);

        Assert.Equal(4, principals!.Count);
        Assert.Contains(principals, principal =>
            principal.PrincipalType == "group" && principal.PrincipalId == "engineering" && principal.GrantCount == 1);
        Assert.Contains(principals, principal =>
            principal.PrincipalType == "role" && principal.PrincipalId == "employee");

        var filtered = await admin.GetFromJsonAsync<List<PrincipalView>>("/api/admin/principals?q=ENG", Json);
        Assert.Equal("engineering", Assert.Single(filtered!).PrincipalId);

        var capped = await admin.GetFromJsonAsync<List<PrincipalView>>("/api/admin/principals?take=1", Json);
        Assert.Single(capped!);

        using var otherTenant = factory.Client("admin", "tenant-b", "administrator");
        var tenantB = await otherTenant.GetFromJsonAsync<List<PrincipalView>>("/api/admin/principals", Json);
        Assert.Equal("engineering", Assert.Single(tenantB!).PrincipalId);
    }

    [Fact]
    public async Task RunListCanBeFilteredByStatusAndDateRange()
    {
        using var factory = new TestWebApplicationFactory();
        using var client = factory.Client("alice", "tenant-a", "employee", "engineering");
        (await client.PostAsJsonAsync("/api/agent/runs", new { goal = "what should I check for payments-api" }))
            .EnsureSuccessStatusCode();

        var completed = await client.GetFromJsonAsync<List<RunListDto>>("/api/agent/runs?status=completed", Json);
        Assert.Equal("Completed", Assert.Single(completed!).Status);

        var failed = await client.GetFromJsonAsync<List<RunListDto>>("/api/agent/runs?status=Failed", Json);
        Assert.Empty(failed!);

        var tomorrow = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)).ToString("yyyy-MM-dd");
        var today = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd");

        var future = await client.GetFromJsonAsync<List<RunListDto>>($"/api/agent/runs?from={tomorrow}", Json);
        Assert.Empty(future!);

        var todayOnly = await client.GetFromJsonAsync<List<RunListDto>>(
            $"/api/agent/runs?from={today}&to={today}", Json);
        Assert.Single(todayOnly!);

        Assert.Equal(HttpStatusCode.BadRequest, (await client.GetAsync("/api/agent/runs?status=bogus")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await client.GetAsync($"/api/agent/runs?from={tomorrow}&to={today}")).StatusCode);
    }

    [Fact]
    public async Task DocumentDetailIsAdministratorOnlyAndCarriesTheIngestionLifecycle()
    {
        using var factory = new TestWebApplicationFactory();
        await SeedAsync(factory);

        using var employee = factory.Client("alice", "tenant-a", "employee", "engineering");
        var forbidden = await employee.GetAsync($"/api/admin/documents/{EngineeringDocument}");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var document = await admin.GetFromJsonAsync<AdminDocumentDetailDto>(
            $"/api/admin/documents/{EngineeringDocument}", Json);

        Assert.NotNull(document);
        Assert.Equal("deployment.md", document!.Name);
        Assert.Equal("Ready", document.State);
        Assert.Contains(document.Grants, grant => grant.PrincipalId == "engineering");

        using var otherTenant = factory.Client("admin", "tenant-b", "administrator");
        var foreign = await otherTenant.GetAsync($"/api/admin/documents/{EngineeringDocument}");
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task ServiceCatalogIsTenantScopedAndReadableByEmployees()
    {
        using var factory = new TestWebApplicationFactory();
        await factory.ServiceHealth.UpsertAsync(new ServiceHealth("tenant-b", "billing-api", "healthy",
            "No errors.", DateTimeOffset.UtcNow), default);

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/services")).StatusCode);

        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");
        var services = await alice.GetFromJsonAsync<List<ServiceDto>>("/api/services", Json);

        var catalog = services!;
        Assert.Equal(["payments-api", "search-api"], catalog.Select(service => service.Name));
        Assert.Equal("degraded", catalog[0].Status);

        using var otherTenant = factory.Client("alice", "tenant-b", "employee", "engineering");
        var foreign = await otherTenant.GetFromJsonAsync<List<ServiceDto>>("/api/services", Json);
        Assert.Equal("billing-api", Assert.Single(foreign!).Name);
    }

    [Fact]
    public async Task OnlyAnAdministratorCanResolveAnIncidentAndTheClosureIsAudited()
    {
        using var factory = new TestWebApplicationFactory();
        var ticket = await factory.Tickets.CreateAsync("tenant-a", "payments-api", "SEV-2",
            "503s for a subset of merchants", "alice", DateTimeOffset.UtcNow, default);

        using var employee = factory.Client("alice", "tenant-a", "employee", "engineering");
        var forbidden = await employee.PostAsync($"/api/admin/incidents/{ticket.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var resolved = await admin.PostAsync($"/api/admin/incidents/{ticket.Id}/resolve", null);
        resolved.EnsureSuccessStatusCode();

        var open = await admin.GetFromJsonAsync<IncidentListDto>("/api/incidents", Json);
        Assert.Empty(open!.Tickets);
        Assert.Contains(factory.Audit.Entries, entry =>
            entry.Action == "incident.resolve" && entry.ActorId == "admin" &&
            entry.ResourceId == ticket.Id.ToString());

        var resolvedHistory = await admin.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=resolved", Json);
        var closed = Assert.Single(resolvedHistory!.Tickets);
        Assert.Equal("resolved", closed.Status);
        Assert.Equal("admin", closed.ResolvedBy);
        Assert.NotNull(closed.ResolvedAt);

        var all = await admin.GetFromJsonAsync<IncidentListDto>("/api/incidents?status=all", Json);
        Assert.Single(all!.Tickets);

        var rejected = await admin.GetAsync("/api/incidents?status=snoozed");
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);

        // A replay finds no open ticket instead of reporting the closure twice.
        var replay = await admin.PostAsync($"/api/admin/incidents/{ticket.Id}/resolve", null);
        Assert.Equal(HttpStatusCode.NotFound, replay.StatusCode);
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

    private sealed record RunListDto(Guid Id, string Status, string Goal);

    private sealed record AccessCheckView(
        Guid DocumentId, string DocumentName, string DocumentState, bool Retrievable,
        bool Allowed, string Reason, List<GrantCheckView> Grants);

    private sealed record GrantCheckView(
        string PrincipalType, string PrincipalId, bool AppliesToDocument, bool GrantsRead,
        bool MatchesPrincipal, bool Counts);

    private sealed record ServiceDto(string Name, string Status, string Summary);

    private sealed record AdminDocumentDetailDto(
        Guid Id, string Name, string State, List<GrantView> Grants, int Attempts,
        string? FailureReason, string? ContentHash, DateTimeOffset? ProcessingStartedAt);

    private sealed record GrantView(string PrincipalType, string PrincipalId);

    private sealed record PrincipalView(string PrincipalType, string PrincipalId, int GrantCount);

    private sealed record IncidentListDto(
        string Source, string Status, string? Message, List<IncidentDto> Tickets);

    private sealed record IncidentDto(
        string Source, Guid? Id, string Reference, string Service, string Severity, string Summary,
        string Status, string? CreatedBy, DateTimeOffset? CreatedAt, string? ResolvedBy,
        DateTimeOffset? ResolvedAt, bool CanResolve);
}
