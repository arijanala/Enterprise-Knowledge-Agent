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
    public async Task<IReadOnlyList<IncidentTicket>> ListOpenAsync(string tenantId, string? service, CancellationToken ct)
    {
        var query = db.IncidentTickets.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Status == "open");
        if (!string.IsNullOrWhiteSpace(service))
            query = query.Where(x => x.Service == service);

        return await query
            .OrderByDescending(x => x.CreatedAt)
            .Select(x => new IncidentTicket(x.Id, x.TenantId, x.Reference, x.Service, x.Severity,
                x.Summary, x.Status, x.CreatedBy, x.CreatedAt))
            .ToListAsync(ct);
    }

    public async Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct)
    {
        var ticket = new IncidentTicket(
            Guid.NewGuid(), tenantId, Reference(now), service, severity, summary, "open", createdBy, now);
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
            CreatedAt = ticket.CreatedAt
        });
        await db.SaveChangesAsync(ct);
        return ticket;
    }

    private static string Reference(DateTimeOffset now) =>
        $"INC-{now:yyyyMMdd}-{Guid.NewGuid().ToString("N")[..4].ToUpperInvariant()}";
}
