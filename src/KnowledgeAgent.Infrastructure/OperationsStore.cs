using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAgent.Infrastructure;

public sealed class PostgresServiceHealthStore(KnowledgeDbContext db) : IServiceHealthStore
{
    public async Task<IReadOnlyList<ServiceHealth>> ListAsync(string tenantId, CancellationToken ct) =>
        await db.ServiceHealth.AsNoTracking()
            .Where(x => x.TenantId == tenantId)
            .OrderBy(x => x.Name)
            .Select(x => new ServiceHealth(x.TenantId, x.Name, x.Status, x.Summary, x.UpdatedAt, x.LastRestartAt))
            .ToListAsync(ct);

    public async Task<ServiceHealth?> GetAsync(string tenantId, string name, CancellationToken ct)
    {
        var row = await db.ServiceHealth.AsNoTracking()
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Name == name, ct);
        return row is null
            ? null
            : new ServiceHealth(row.TenantId, row.Name, row.Status, row.Summary, row.UpdatedAt, row.LastRestartAt);
    }

    public async Task UpsertAsync(ServiceHealth health, CancellationToken ct)
    {
        var row = await db.ServiceHealth
            .SingleOrDefaultAsync(x => x.TenantId == health.TenantId && x.Name == health.Name, ct);
        if (row is null)
        {
            row = new ServiceHealthRow { TenantId = health.TenantId, Name = health.Name };
            db.ServiceHealth.Add(row);
        }

        row.Status = health.Status;
        row.Summary = health.Summary;
        row.UpdatedAt = health.UpdatedAt;
        row.LastRestartAt = health.LastRestartAt;
        await db.SaveChangesAsync(ct);
    }

    public async Task RecordRestartAsync(string tenantId, string name, DateTimeOffset at, CancellationToken ct)
    {
        var row = await db.ServiceHealth
            .SingleOrDefaultAsync(x => x.TenantId == tenantId && x.Name == name, ct);
        if (row is null) return;

        row.LastRestartAt = at;
        row.UpdatedAt = at;
        row.Summary = $"Restart requested at {at:u}. No infrastructure was touched by this reference build.";
        await db.SaveChangesAsync(ct);
    }
}

public sealed class PostgresIncidentTicketStore(KnowledgeDbContext db) : IIncidentTicketStore
{
    public async Task<IReadOnlyList<IncidentTicket>> ListAsync(
        string tenantId, string? service, string? status, int take, CancellationToken ct)
    {
        var query = db.IncidentTickets.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (!string.IsNullOrWhiteSpace(service))
            query = query.Where(x => x.Service == service);
        if (!string.IsNullOrWhiteSpace(status))
            query = query.Where(x => x.Status == status);

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Take(Math.Clamp(take, 1, 200))
            .Select(x => new IncidentTicket(x.Id, x.TenantId, x.Reference, x.Service, x.Severity,
                x.Summary, x.Status, x.CreatedBy, x.CreatedAt, x.ResolvedBy, x.ResolvedAt,
                x.CreatedByDisplayName, x.ResolvedByDisplayName))
            .ToListAsync(ct);
    }

    public Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct) =>
        CreateAsync(tenantId, service, severity, summary, createdBy, now, ct, null);

    public async Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct, string? createdByDisplayName)
    {
        var ticket = new IncidentTicket(
            Guid.NewGuid(), tenantId, Reference(now), service, severity, summary, "open", createdBy, now,
            CreatedByDisplayName: createdByDisplayName);
        db.IncidentTickets.Add(new IncidentTicketRow
        {
            Id = ticket.Id,
            TenantId = ticket.TenantId,
            Reference = ticket.Reference,
            Service = ticket.Service,
            Severity = ticket.Severity,
            Summary = ticket.Summary,
            Status = ticket.Status,
            CreatedBy = ticket.CreatedBy,
            CreatedByDisplayName = ticket.CreatedByDisplayName,
            CreatedAt = ticket.CreatedAt
        });
        await db.SaveChangesAsync(ct);
        return ticket;
    }

    public Task<IncidentTicket?> ResolveAsync(
        Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct) =>
        ResolveAsync(id, tenantId, resolvedBy, now, ct, null);

    public async Task<IncidentTicket?> ResolveAsync(
        Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct,
        string? resolvedByDisplayName)
    {
        // Conditional update: a ticket another request already resolved no longer matches, so the
        // second caller learns nothing changed instead of overwriting the closure.
        var affected = await db.IncidentTickets
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == "open")
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, "resolved")
                .SetProperty(x => x.ResolvedBy, (string?)resolvedBy)
                .SetProperty(x => x.ResolvedByDisplayName, resolvedByDisplayName)
                .SetProperty(x => x.ResolvedAt, (DateTimeOffset?)now), ct);
        if (affected == 0) return null;

        var row = await db.IncidentTickets.AsNoTracking()
            .SingleAsync(x => x.Id == id && x.TenantId == tenantId, ct);
        return new IncidentTicket(row.Id, row.TenantId, row.Reference, row.Service, row.Severity,
            row.Summary, row.Status, row.CreatedBy, row.CreatedAt, row.ResolvedBy, row.ResolvedAt,
            row.CreatedByDisplayName, row.ResolvedByDisplayName);
    }

    private static string Reference(DateTimeOffset now) =>
        $"INC-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
}
