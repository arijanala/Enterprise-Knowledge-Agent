using System.Security.Claims;
using System.Text.Encodings.Web;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.SecurityTests;

public sealed class TestAuthHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "Test";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-Sub", out var subject) || string.IsNullOrWhiteSpace(subject))
            return Task.FromResult(AuthenticateResult.NoResult());

        var tenant = Request.Headers["X-Test-Tenant"].ToString();
        var roles = Split(Request.Headers["X-Test-Roles"].ToString());
        var groups = Split(Request.Headers["X-Test-Groups"].ToString());
        var claims = new List<Claim>
        {
            new("sub", subject.ToString()),
            new("tenant_id", tenant)
        };
        var name = Request.Headers["X-Test-Name"].ToString();
        if (!string.IsNullOrWhiteSpace(name)) claims.Add(new Claim("name", name));
        if (Request.Headers["X-Test-No-Username"].ToString() != "1")
        {
            var username = Request.Headers.TryGetValue("X-Test-Username", out var configured)
                ? configured.ToString()
                : subject.ToString();
            if (!string.IsNullOrWhiteSpace(username)) claims.Add(new Claim("preferred_username", username));
        }
        claims.AddRange(roles.Select(role => new Claim("roles", role)));
        claims.AddRange(groups.Select(group => new Claim("groups", group)));
        var identity = new ClaimsIdentity(claims, SchemeName, "preferred_username", "roles");
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
        return Task.FromResult(AuthenticateResult.Success(ticket));
    }

    private static string[] Split(string value) =>
        value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed class TestWebApplicationFactory(
    bool queueRuns = false, IReadOnlyDictionary<string, string?>? settings = null,
    ITicketReader? ticketReader = null, ITicketCreator? ticketCreator = null,
    bool testAuthentication = true) : WebApplicationFactory<Program>
{
    public InMemoryDocumentRepository Repository { get; } = new(TimeProvider.System);
    public FakeVectorSearch VectorSearch { get; } = new();
    public FakeEmbeddingClient Embeddings { get; } = new();
    public FakeVectorWriter VectorWriter { get; } = new();
    public InMemoryDocumentStorage Storage { get; } = new();
    public FakeTextExtractor Extractor { get; } = new();
    public InMemoryAuditLog Audit { get; } = new();
    public InMemoryAgentRunStore AgentRuns { get; } = new();
    public FakeAgentModel AgentModel { get; } = new();
    public InMemoryServiceHealthStore ServiceHealth { get; } = new();
    public InMemoryIncidentTicketStore Tickets { get; } = new();
    public InMemoryModelSettingsStore ModelSettings { get; } = new();
    public InMemoryPlaybookStore Playbooks { get; } = new();
    public FakeModelConnectionTester ModelTester { get; } = new();
    public FakeModelCliProbe CliProbe { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("Database:AutoMigrate", "false");
        // Endpoint tests assert the first outcome of a POST, so they run inline rather than polling
        // a background worker. Tests that exercise the queue opt in through the constructor.
        builder.UseSetting("Agent:QueueRuns", queueRuns ? "true" : "false");
        builder.UseSetting("Agent:QueuePollSeconds", "1");
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
            builder.UseSetting(key, value);
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDocumentRepository>();
            services.RemoveAll<IVectorSearch>();
            services.RemoveAll<IEmbeddingClient>();
            services.RemoveAll<IVectorAclWriter>();
            services.RemoveAll<IVectorIndexWriter>();
            services.RemoveAll<IDocumentStorage>();
            services.RemoveAll<IDocumentTextExtractor>();
            services.RemoveAll<IAuditLog>();
            services.RemoveAll<IAgentRunStore>();
            services.RemoveAll<IAgentModel>();
            services.RemoveAll<IServiceHealthStore>();
            services.RemoveAll<IIncidentTicketStore>();
            services.RemoveAll<IModelSettingsStore>();
            services.RemoveAll<IPlaybookStore>();
            services.RemoveAll<IModelConnectionTester>();
            services.RemoveAll<IModelCliProbe>();
            if (ticketReader is not null)
            {
                services.RemoveAll<ITicketReader>();
                services.AddSingleton(ticketReader);
            }
            if (ticketCreator is not null)
            {
                services.RemoveAll<ITicketCreator>();
                services.AddSingleton(ticketCreator);
            }

            services.AddSingleton<IDocumentRepository>(Repository);
            services.AddSingleton<IVectorSearch>(VectorSearch);
            services.AddSingleton<IEmbeddingClient>(Embeddings);
            services.AddSingleton<IVectorAclWriter>(VectorWriter);
            services.AddSingleton<IVectorIndexWriter>(VectorWriter);
            services.AddSingleton<IDocumentStorage>(Storage);
            services.AddSingleton<IDocumentTextExtractor>(Extractor);
            services.AddSingleton<IAuditLog>(Audit);
            services.AddSingleton<IAgentRunStore>(AgentRuns);
            services.AddSingleton<IAgentModel>(AgentModel);
            services.AddSingleton<IServiceHealthStore>(ServiceHealth);
            services.AddSingleton<IIncidentTicketStore>(Tickets);
            services.AddSingleton<IModelSettingsStore>(ModelSettings);
            services.AddSingleton<IPlaybookStore>(Playbooks);
            services.AddSingleton<IModelConnectionTester>(ModelTester);
            services.AddSingleton<IModelCliProbe>(CliProbe);

            // The JWT lane keeps the real bearer authentication from Program.cs so negative token
            // tests exercise the same validation configuration used in production.
            if (testAuthentication)
            {
                services.AddAuthentication(TestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            }
        });
    }

    public HttpClient Client(string subject = "alice", string tenant = "tenant-a", string roles = "employee", string groups = "",
        string? name = null, string? username = null, bool includeUsername = true)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Sub", subject);
        client.DefaultRequestHeaders.Add("X-Test-Tenant", tenant);
        client.DefaultRequestHeaders.Add("X-Test-Roles", roles);
        if (!string.IsNullOrWhiteSpace(groups)) client.DefaultRequestHeaders.Add("X-Test-Groups", groups);
        if (name is not null) client.DefaultRequestHeaders.Add("X-Test-Name", name);
        if (username is not null) client.DefaultRequestHeaders.Add("X-Test-Username", username);
        if (!includeUsername) client.DefaultRequestHeaders.Add("X-Test-No-Username", "1");
        return client;
    }
}

public sealed class FakeVectorSearch : IVectorSearch
{
    public List<RetrievedChunk> Chunks { get; } = new();
    public Exception? Failure { get; set; }

    public Task<IReadOnlyList<RetrievedChunk>> SearchAsync(string question, AccessScope scope, int limit, CancellationToken ct)
    {
        if (Failure is not null) throw Failure;
        return Task.FromResult<IReadOnlyList<RetrievedChunk>>(Chunks.Take(limit).ToArray());
    }
}

public sealed class FakeEmbeddingClient : IEmbeddingClient
{
    public string ModelId => "BAAI/bge-small-en-v1.5";
    public int Dimensions => 384;
    public Task<float[]> EmbedAsync(string text, bool isQuery, CancellationToken ct) => Task.FromResult(new float[Dimensions]);
}

public sealed class FakeVectorWriter : IVectorAclWriter, IVectorIndexWriter
{
    public List<(string TenantId, Guid DocumentId, IReadOnlyList<DocumentGrant> Grants)> AclUpdates { get; } = new();
    public List<(string TenantId, Guid DocumentId)> Deletes { get; } = new();
    public int Ensured { get; private set; }

    public Task EnsureCollectionAsync(CancellationToken ct) { Ensured++; return Task.CompletedTask; }
    public Task ReplaceDocumentChunksAsync(DocumentRecord document, IReadOnlyList<DocumentGrant> grants, IReadOnlyList<DocumentChunk> chunks, CancellationToken ct) => Task.CompletedTask;
    public Task ReplaceDocumentAclAsync(string tenantId, Guid documentId, IReadOnlyList<DocumentGrant> grants, CancellationToken ct)
    {
        AclUpdates.Add((tenantId, documentId, grants));
        return Task.CompletedTask;
    }
    public Task DeleteDocumentAsync(string tenantId, Guid documentId, CancellationToken ct)
    {
        Deletes.Add((tenantId, documentId));
        return Task.CompletedTask;
    }
}

public sealed class InMemoryDocumentStorage : IDocumentStorage
{
    public Dictionary<string, byte[]> Files { get; } = new(StringComparer.Ordinal);

    public async Task<string> SaveAsync(string tenantId, Guid documentId, string fileName, Stream content, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        var key = $"{tenantId}/{documentId:N}/{fileName}";
        Files[key] = buffer.ToArray();
        return key;
    }

    public Task<Stream> OpenReadAsync(string storageKey, CancellationToken ct) =>
        Task.FromResult<Stream>(new MemoryStream(Files[storageKey], writable: false));

    public Task DeleteAsync(string storageKey, CancellationToken ct)
    {
        Files.Remove(storageKey);
        return Task.CompletedTask;
    }
}

public sealed class FakeTextExtractor : IDocumentTextExtractor
{
    public bool Supports(string fileName) => true;
    public Task<string> ExtractAsync(Stream content, string fileName, CancellationToken ct) => Task.FromResult("Extracted policy text.");
}

public sealed class InMemoryAuditLog : IAuditLog
{
    private readonly List<(string TenantId, AuditEntry Entry)> _entries = [];

    public IReadOnlyList<AuditEntry> Entries
    {
        get { lock (_entries) return _entries.Select(x => x.Entry).ToArray(); }
    }

    public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
        string? resourceId, string? detail, string? correlationId, CancellationToken ct) =>
        RecordAsync(tenantId, actorId, null, action, resourceType, resourceId, detail, correlationId, ct);

    public Task RecordAsync(string tenantId, string actorId, string? actorDisplayName, string action,
        string resourceType, string? resourceId, string? detail, string? correlationId, CancellationToken ct)
    {
        lock (_entries)
        {
            _entries.Add((tenantId, new AuditEntry(Guid.NewGuid(), actorId, action, resourceType,
                resourceId, detail, correlationId, DateTimeOffset.UtcNow, actorDisplayName)));
        }
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct)
    {
        lock (_entries)
        {
            return Task.FromResult<IReadOnlyList<AuditEntry>>(_entries
                .Where(x => x.TenantId == tenantId)
                .Select(x => x.Entry)
                .OrderByDescending(x => x.CreatedAt)
                .Take(take)
                .ToArray());
        }
    }

    public Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct)
    {
        lock (_entries) _entries.RemoveAll(x => x.Entry.CreatedAt < olderThan);
        return Task.CompletedTask;
    }
}
