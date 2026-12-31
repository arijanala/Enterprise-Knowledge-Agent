using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.SecurityTests;

public sealed class FakeAgentModel : IAgentModel
{
    public Queue<string> Responses { get; } = new();

    public int Requests { get; private set; }

    public string DefaultAnswer { get; set; } =
        """{"thought":"nothing to do","action":"answer","answer":"No action needed."}""";

    public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
    {
        Requests++;
        return Task.FromResult(new AgentModelResponse(
            Responses.Count > 0 ? Responses.Dequeue() : DefaultAnswer, "fake-model"));
    }
}

public sealed class FakeModelConnectionTester : IModelConnectionTester
{
    public ModelConnectionStatus Status { get; set; } = ModelConnectionStatus.Success;
    public string Message { get; set; } = "The provider returned a usable response to the fixed connection-test prompt.";
    public int Calls { get; private set; }
    public string? LastModel { get; private set; }

    public Task<ModelConnectionTestResult> TestAsync(string model, CancellationToken ct)
    {
        Calls++;
        LastModel = model;
        return Task.FromResult(new ModelConnectionTestResult(
            model, model.Contains('/') ? model[..model.IndexOf('/')] : "opencode",
            Status, Message, DateTimeOffset.UtcNow));
    }
}

public sealed class FakeModelCliProbe : IModelCliProbe
{
    public bool Reachable { get; set; } = true;
    public string Detail { get; set; } = "opencode test fixture";
    public int Calls { get; private set; }

    public Task<CliProbeResult> ProbeAsync(CancellationToken ct)
    {
        Calls++;
        return Task.FromResult(new CliProbeResult(Reachable, Detail));
    }
}

public sealed class InMemoryServiceHealthStore : IServiceHealthStore
{
    private readonly Dictionary<string, ServiceHealth> _services = new(StringComparer.OrdinalIgnoreCase);

    public InMemoryServiceHealthStore()
    {
        var now = DateTimeOffset.UtcNow;
        _services[Key("tenant-a", "payments-api")] =
            new ServiceHealth("tenant-a", "payments-api", "degraded", "Elevated 503 rate on checkout.", now);
        _services[Key("tenant-a", "search-api")] =
            new ServiceHealth("tenant-a", "search-api", "healthy", "p95 latency 180 ms.", now);
    }

    public Task<IReadOnlyList<ServiceHealth>> ListAsync(string tenantId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ServiceHealth>>(
            _services.Values.Where(service => service.TenantId == tenantId).ToArray());

    public Task<ServiceHealth?> GetAsync(string tenantId, string name, CancellationToken ct) =>
        Task.FromResult(_services.TryGetValue(Key(tenantId, name), out var service) ? service : null);

    public Task UpsertAsync(ServiceHealth health, CancellationToken ct)
    {
        _services[Key(health.TenantId, health.Name)] = health;
        return Task.CompletedTask;
    }

    public Task RecordRestartAsync(string tenantId, string name, DateTimeOffset at, CancellationToken ct)
    {
        if (_services.TryGetValue(Key(tenantId, name), out var service))
            _services[Key(tenantId, name)] = service with
            {
                LastRestartAt = at,
                UpdatedAt = at,
                Summary = "Restart recorded by the reference build."
            };
        return Task.CompletedTask;
    }

    private static string Key(string tenantId, string name) => $"{tenantId}|{name}";
}

public sealed class InMemoryIncidentTicketStore : IIncidentTicketStore
{
    private readonly List<IncidentTicket> _tickets = [];

    public Task<IReadOnlyList<IncidentTicket>> ListAsync(
        string tenantId, string? service, string? status, int take, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<IncidentTicket>>(_tickets
            .Where(ticket => ticket.TenantId == tenantId &&
                             (status is null || ticket.Status == status) &&
                             (service is null || ticket.Service == service))
            .OrderByDescending(ticket => ticket.CreatedAt)
            .Take(take)
            .ToArray());

    public Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct) =>
        CreateAsync(tenantId, service, severity, summary, createdBy, now, ct, null);

    public Task<IncidentTicket> CreateAsync(
        string tenantId, string service, string severity, string summary, string createdBy,
        DateTimeOffset now, CancellationToken ct, string? createdByDisplayName)
    {
        var ticket = new IncidentTicket(Guid.NewGuid(), tenantId, $"INC-{_tickets.Count + 1:0000}",
            service, severity, summary, "open", createdBy, now,
            CreatedByDisplayName: createdByDisplayName);
        _tickets.Add(ticket);
        return Task.FromResult(ticket);
    }

    public Task<IncidentTicket?> ResolveAsync(
        Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct) =>
        ResolveAsync(id, tenantId, resolvedBy, now, ct, null);

    public Task<IncidentTicket?> ResolveAsync(
        Guid id, string tenantId, string resolvedBy, DateTimeOffset now, CancellationToken ct,
        string? resolvedByDisplayName)
    {
        var index = _tickets.FindIndex(ticket =>
            ticket.Id == id && ticket.TenantId == tenantId && ticket.Status == "open");
        if (index < 0) return Task.FromResult<IncidentTicket?>(null);

        _tickets[index] = _tickets[index] with
        {
            Status = "resolved",
            ResolvedBy = resolvedBy,
            ResolvedByDisplayName = resolvedByDisplayName,
            ResolvedAt = now
        };
        return Task.FromResult<IncidentTicket?>(_tickets[index]);
    }
}
