using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// Seeds the demo corpus and service catalog for tenant-a. Runbooks are embedded resources, so the
/// worker needs no extra volume or network access; uploads deduplicate by content hash and service
/// rows are only inserted when missing, which makes repeated starts idempotent.
/// </summary>
public sealed class DemoDataSeeder(
    IServiceScopeFactory scopeFactory,
    ILogger<DemoDataSeeder> logger) : BackgroundService
{
    public const string TenantId = "tenant-a";

    /// <summary>File name, department and the roles allowed to read it.</summary>
    private static readonly (string FileName, string Department, string[] Roles)[] Runbooks =
    [
        ("payment-api-runbook.md", "Engineering", ["employee"]),
        ("deployment-procedure.md", "Engineering", ["employee"]),
        ("incident-response.md", "Engineering", ["employee"]),
        ("access-review.md", "Security", ["employee"])
    ];

    private static readonly (string Name, string Status, string Summary)[] Services =
    [
        ("payments-api", "degraded", "Elevated 503 rate on the checkout endpoint since 09:12 UTC."),
        ("search-api", "healthy", "p95 latency 180 ms; no error budget burn."),
        ("identity", "healthy", "No authentication errors in the last 24 hours.")
    ];

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Give the API a moment to apply migrations and bootstrap the vector collection.
        try { await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken); }
        catch (OperationCanceledException) { return; }

        foreach (var (fileName, department, roles) in Runbooks)
        {
            try
            {
                await SeedRunbookAsync(fileName, department, roles, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // A missing corpus must not take the worker down; the ingestion pipeline reports
                // failures through document state and metrics.
                logger.LogError(ex, "Seeding runbook {Runbook} failed", fileName);
            }
        }

        try
        {
            await SeedServicesAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Seeding the service catalog failed");
        }

        try
        {
            await SeedPlaybookAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Seeding the starter playbook failed");
        }
    }

    private async Task SeedPlaybookAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPlaybookStore>();
        var existing = await store.ListAsync(TenantId, publishedOnly: false, ct);
        if (existing.Any(p => string.Equals(p.Name, PlaybookService.StarterName, StringComparison.OrdinalIgnoreCase)))
            return;

        var service = scope.ServiceProvider.GetRequiredService<PlaybookService>();
        var now = scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow();
        var starter = PlaybookService.Starter(TenantId, "system", now);
        var validation = scope.ServiceProvider.GetRequiredService<PlaybookValidator>().Validate(starter);
        if (!validation.Valid)
        {
            logger.LogWarning("Starter playbook validation failed: {Errors}", string.Join("; ", validation.Errors));
            return;
        }

        var created = await store.CreateDraftAsync(starter, ct);
        await service.PublishAsync(created.Id, TenantId, "system", ct);
        logger.LogInformation("Starter playbook {Name} v{Version} seeded", created.Name, created.Version);
    }

    private async Task SeedRunbookAsync(string fileName, string department, string[] roles, CancellationToken ct)
    {
        var assembly = typeof(DemoDataSeeder).Assembly;
        var resource = assembly.GetManifestResourceNames()
            .SingleOrDefault(name => name.EndsWith("." + fileName, StringComparison.Ordinal))
            ?? throw new InvalidOperationException($"Embedded runbook '{fileName}' was not found.");

        await using var source = assembly.GetManifestResourceStream(resource)
            ?? throw new InvalidOperationException($"Embedded runbook '{fileName}' could not be opened.");
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();

        await using var scope = scopeFactory.CreateAsyncScope();
        var uploader = scope.ServiceProvider.GetRequiredService<DocumentUploadService>();
        var documents = scope.ServiceProvider.GetRequiredService<IDocumentRepository>();

        using var content = new MemoryStream(bytes);
        var uploaded = await uploader.UploadAsync(
            TenantId, fileName, department, "text/markdown", content, bytes.Length, ct);

        // Grants are written before ingestion, so the first indexed chunks already carry the ACL.
        var grants = roles
            .Select(role => new DocumentGrant(uploaded.Document.Id, PrincipalType.Role, role, PermissionLevel.Read))
            .ToArray();
        await documents.ReplaceGrantsAsync(uploaded.Document.Id, TenantId, grants, ct);

        logger.LogInformation(
            "Runbook {Runbook} {State} (document {DocumentId}, {Roles})",
            fileName, uploaded.Created ? "seeded" : "already present", uploaded.Document.Id, string.Join(',', roles));
    }

    private async Task SeedServicesAsync(CancellationToken ct)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var services = scope.ServiceProvider.GetRequiredService<IServiceHealthStore>();
        var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
        var now = clock.GetUtcNow();

        foreach (var (name, status, summary) in Services)
        {
            if (await services.GetAsync(TenantId, name, ct) is not null) continue;
            await services.UpsertAsync(new ServiceHealth(TenantId, name, status, summary, now), ct);
            logger.LogInformation("Service {Service} seeded ({Status})", name, status);
        }
    }
}
