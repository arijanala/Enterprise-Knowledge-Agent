using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAgent.Infrastructure;

public sealed class InMemoryModelSettingsStore : IModelSettingsStore
{
    private readonly object _gate = new();
    private string? _selected;
    private ModelConnectionTestResult? _lastTest;

    public Task<string?> GetSelectedModelAsync(CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_selected);
    }

    public Task SetSelectedModelAsync(string model, CancellationToken ct)
    {
        lock (_gate) _selected = model;
        return Task.CompletedTask;
    }

    public Task<ModelConnectionTestResult?> GetLastTestAsync(CancellationToken ct)
    {
        lock (_gate) return Task.FromResult(_lastTest);
    }

    public Task SaveLastTestAsync(ModelConnectionTestResult result, CancellationToken ct)
    {
        lock (_gate) _lastTest = result;
        return Task.CompletedTask;
    }
}

public sealed class PostgresModelSettingsStore(KnowledgeDbContext db) : IModelSettingsStore
{
    private const string SingletonId = "default";

    public async Task<string?> GetSelectedModelAsync(CancellationToken ct) =>
        (await db.ModelSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == SingletonId, ct))?.SelectedModel;

    public async Task SetSelectedModelAsync(string model, CancellationToken ct)
    {
        var row = await db.ModelSettings.SingleOrDefaultAsync(x => x.Id == SingletonId, ct);
        if (row is null)
        {
            row = new ModelSettingsRow { Id = SingletonId };
            db.ModelSettings.Add(row);
        }
        row.SelectedModel = model;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }

    public async Task<ModelConnectionTestResult?> GetLastTestAsync(CancellationToken ct)
    {
        var row = await db.ModelSettings.AsNoTracking().SingleOrDefaultAsync(x => x.Id == SingletonId, ct);
        if (row?.LastTestAt is null || row.LastTestStatus is null) return null;
        return new ModelConnectionTestResult(
            row.LastTestModel ?? string.Empty,
            row.LastTestRoute ?? string.Empty,
            (ModelConnectionStatus)row.LastTestStatus.Value,
            row.LastTestMessage ?? string.Empty,
            row.LastTestAt.Value);
    }

    public async Task SaveLastTestAsync(ModelConnectionTestResult result, CancellationToken ct)
    {
        var row = await db.ModelSettings.SingleOrDefaultAsync(x => x.Id == SingletonId, ct);
        if (row is null)
        {
            row = new ModelSettingsRow { Id = SingletonId };
            db.ModelSettings.Add(row);
        }
        row.LastTestModel = result.Model;
        row.LastTestRoute = result.Route;
        row.LastTestStatus = (int)result.Status;
        row.LastTestMessage = result.Message;
        row.LastTestAt = result.TestedAt;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
    }
}

public sealed class InMemoryPlaybookStore : IPlaybookStore
{
    private readonly object _gate = new();
    private readonly List<PlaybookRecord> _playbooks = [];

    public Task<PlaybookRecord> CreateDraftAsync(PlaybookRecord playbook, CancellationToken ct)
    {
        lock (_gate)
        {
            if (_playbooks.Any(existing => existing.TenantId == playbook.TenantId &&
                    string.Equals(existing.Name, playbook.Name, StringComparison.OrdinalIgnoreCase) &&
                    existing.Version == playbook.Version))
                throw new ConflictException("A playbook with this name and version already exists.");
            _playbooks.Add(playbook);
            return Task.FromResult(playbook);
        }
    }

    public Task<PlaybookRecord?> UpdateDraftAsync(PlaybookRecord playbook, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _playbooks.FindIndex(existing =>
                existing.Id == playbook.Id && existing.TenantId == playbook.TenantId &&
                existing.Status == PlaybookStatus.Draft);
            if (index < 0) return Task.FromResult<PlaybookRecord?>(null);
            _playbooks[index] = playbook;
            return Task.FromResult<PlaybookRecord?>(playbook);
        }
    }

    public Task<PlaybookRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult(_playbooks.FirstOrDefault(p => p.Id == id && p.TenantId == tenantId));
    }

    public Task<IReadOnlyList<PlaybookRecord>> ListAsync(string tenantId, bool publishedOnly, CancellationToken ct)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlyList<PlaybookRecord>>(_playbooks
                .Where(p => p.TenantId == tenantId && (!publishedOnly || p.Status == PlaybookStatus.Published))
                .OrderByDescending(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenByDescending(p => p.Version)
                .ToArray());
    }

    public Task<bool> TryPublishAsync(Guid id, string tenantId, string publishedBy, DateTimeOffset now,
        string validationSummary, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _playbooks.FindIndex(p => p.Id == id && p.TenantId == tenantId && p.Status == PlaybookStatus.Draft);
            if (index < 0) return Task.FromResult(false);
            _playbooks[index] = _playbooks[index] with
            {
                Status = PlaybookStatus.Published,
                PublishedAt = now,
                PublishedBy = publishedBy,
                UpdatedAt = now,
                ValidationSummary = validationSummary
            };
            return Task.FromResult(true);
        }
    }

    public Task<bool> TryRetireAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct)
    {
        lock (_gate)
        {
            var index = _playbooks.FindIndex(p => p.Id == id && p.TenantId == tenantId &&
                p.Status is PlaybookStatus.Published or PlaybookStatus.Draft);
            if (index < 0) return Task.FromResult(false);
            _playbooks[index] = _playbooks[index] with
            {
                Status = PlaybookStatus.Retired,
                RetiredAt = now,
                UpdatedAt = now
            };
            return Task.FromResult(true);
        }
    }

    public Task<int> NextVersionAsync(string tenantId, string name, CancellationToken ct)
    {
        lock (_gate)
        {
            var max = _playbooks
                .Where(p => p.TenantId == tenantId && string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                .Select(p => p.Version)
                .DefaultIfEmpty(0)
                .Max();
            return Task.FromResult(max + 1);
        }
    }
}

public sealed class PostgresPlaybookStore(KnowledgeDbContext db) : IPlaybookStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PlaybookRecord> CreateDraftAsync(PlaybookRecord playbook, CancellationToken ct)
    {
        var row = ToRow(playbook);
        db.Playbooks.Add(row);
        try
        {
            await db.SaveChangesAsync(ct);
            return playbook;
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: "23505" })
        {
            db.Entry(row).State = EntityState.Detached;
            throw new ConflictException("A playbook with this name and version already exists.");
        }
    }

    public async Task<PlaybookRecord?> UpdateDraftAsync(PlaybookRecord playbook, CancellationToken ct)
    {
        var row = await db.Playbooks.SingleOrDefaultAsync(x =>
            x.Id == playbook.Id && x.TenantId == playbook.TenantId && x.Status == PlaybookStatus.Draft, ct);
        if (row is null) return null;
        row.Name = playbook.Name;
        row.Service = playbook.Service;
        row.GoalTemplate = playbook.GoalTemplate;
        row.AllowedTools = playbook.AllowedTools;
        row.RequiredEvidenceSources = playbook.RequiredEvidenceSources;
        row.ApprovalExpectationsJson = JsonSerializer.Serialize(playbook.ApprovalExpectations, Json);
        row.VerificationStepsJson = JsonSerializer.Serialize(playbook.VerificationSteps, Json);
        row.UpdatedAt = playbook.UpdatedAt;
        await db.SaveChangesAsync(ct);
        return playbook;
    }

    public async Task<PlaybookRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var row = await db.Playbooks.AsNoTracking()
            .SingleOrDefaultAsync(x => x.Id == id && x.TenantId == tenantId, ct);
        return row is null ? null : Map(row);
    }

    public async Task<IReadOnlyList<PlaybookRecord>> ListAsync(string tenantId, bool publishedOnly, CancellationToken ct)
    {
        var query = db.Playbooks.AsNoTracking().Where(x => x.TenantId == tenantId);
        if (publishedOnly) query = query.Where(x => x.Status == PlaybookStatus.Published);
        var rows = await query
            .OrderByDescending(x => x.Name)
            .ThenByDescending(x => x.Version)
            .ToListAsync(ct);
        return rows.Select(Map).ToArray();
    }

    public async Task<bool> TryPublishAsync(Guid id, string tenantId, string publishedBy, DateTimeOffset now,
        string validationSummary, CancellationToken ct)
    {
        var affected = await db.Playbooks
            .Where(x => x.Id == id && x.TenantId == tenantId && x.Status == PlaybookStatus.Draft)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, PlaybookStatus.Published)
                .SetProperty(x => x.PublishedAt, (DateTimeOffset?)now)
                .SetProperty(x => x.PublishedBy, publishedBy)
                .SetProperty(x => x.UpdatedAt, now)
                .SetProperty(x => x.ValidationSummary, validationSummary), ct);
        return affected > 0;
    }

    public async Task<bool> TryRetireAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct)
    {
        var affected = await db.Playbooks
            .Where(x => x.Id == id && x.TenantId == tenantId &&
                (x.Status == PlaybookStatus.Published || x.Status == PlaybookStatus.Draft))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(x => x.Status, PlaybookStatus.Retired)
                .SetProperty(x => x.RetiredAt, (DateTimeOffset?)now)
                .SetProperty(x => x.UpdatedAt, now), ct);
        return affected > 0;
    }

    public async Task<int> NextVersionAsync(string tenantId, string name, CancellationToken ct)
    {
        var max = await db.Playbooks.AsNoTracking()
            .Where(x => x.TenantId == tenantId && x.Name.ToLower() == name.ToLower())
            .Select(x => (int?)x.Version)
            .MaxAsync(ct) ?? 0;
        return max + 1;
    }

    private static PlaybookRow ToRow(PlaybookRecord p) => new()
    {
        Id = p.Id,
        TenantId = p.TenantId,
        Name = p.Name,
        Version = p.Version,
        Service = p.Service,
        GoalTemplate = p.GoalTemplate,
        AllowedTools = p.AllowedTools,
        RequiredEvidenceSources = p.RequiredEvidenceSources,
        ApprovalExpectationsJson = JsonSerializer.Serialize(p.ApprovalExpectations, Json),
        VerificationStepsJson = JsonSerializer.Serialize(p.VerificationSteps, Json),
        Status = p.Status,
        CreatedBy = p.CreatedBy,
        CreatedAt = p.CreatedAt,
        UpdatedAt = p.UpdatedAt,
        PublishedAt = p.PublishedAt,
        PublishedBy = p.PublishedBy,
        RetiredAt = p.RetiredAt,
        ValidationSummary = p.ValidationSummary
    };

    private static PlaybookRecord Map(PlaybookRow row) => new(
        row.Id, row.TenantId, row.Name, row.Version, row.Service, row.GoalTemplate,
        row.AllowedTools, row.RequiredEvidenceSources,
        JsonSerializer.Deserialize<PlaybookApprovalExpectation[]>(row.ApprovalExpectationsJson, Json) ?? [],
        JsonSerializer.Deserialize<PlaybookVerificationStep[]>(row.VerificationStepsJson, Json) ?? [],
        row.Status, row.CreatedBy, row.CreatedAt, row.UpdatedAt,
        row.PublishedAt, row.PublishedBy, row.RetiredAt, row.ValidationSummary);
}
