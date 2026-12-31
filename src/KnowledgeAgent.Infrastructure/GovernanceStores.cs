using KnowledgeAgent.Application;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// Append-only audit trail for document lifecycle, ACL changes and agent-visible reads.
/// Detail strings carry identifiers and counts only; never document or answer text.
/// </summary>
public sealed class PostgresAuditLog(KnowledgeDbContext db, TimeProvider clock) : IAuditLog
{
    public Task RecordAsync(string tenantId, string actorId, string action, string resourceType,
        string? resourceId, string? detail, string? correlationId, CancellationToken ct) =>
        RecordAsync(tenantId, actorId, null, action, resourceType, resourceId, detail, correlationId, ct);

    public async Task RecordAsync(string tenantId, string actorId, string? actorDisplayName, string action,
        string resourceType, string? resourceId, string? detail, string? correlationId, CancellationToken ct)
    {
        db.AuditEvents.Add(new AuditEventRow
        {
            Id = Guid.NewGuid(),
            TenantId = tenantId,
            ActorId = actorId,
            ActorDisplayName = Truncate(actorDisplayName, 256),
            Action = action.Length <= 64 ? action : action[..64],
            ResourceType = resourceType.Length <= 32 ? resourceType : resourceType[..32],
            ResourceId = Truncate(resourceId, 256),
            Detail = Truncate(detail, 1024),
            CorrelationId = Truncate(correlationId, 64),
            CreatedAt = clock.GetUtcNow()
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<AuditEntry>> ListAsync(string tenantId, int take, CancellationToken ct) =>
        await db.AuditEvents.AsNoTracking()
            .Where(e => e.TenantId == tenantId)
            .OrderByDescending(e => e.CreatedAt)
            .Take(take)
            .Select(e => new AuditEntry(e.Id, e.ActorId, e.Action, e.ResourceType, e.ResourceId, e.Detail, e.CorrelationId, e.CreatedAt, e.ActorDisplayName))
            .ToListAsync(ct);

    public async Task PurgeAsync(DateTimeOffset olderThan, CancellationToken ct) =>
        await db.AuditEvents.Where(e => e.CreatedAt < olderThan).ExecuteDeleteAsync(ct);

    private static string? Truncate(string? value, int max) =>
        value is null || value.Length <= max ? value : value[..max];
}
