using System.Security.Claims;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Runbooks;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Api;

public sealed record RunbookSearchResponse(
    IReadOnlyList<RunbookPassage> Passages,
    int RetrievedCandidates,
    int RejectedCandidates);

/// <summary>One catalog service with the status the agent's health tool would read.</summary>
public sealed record ServiceHealthResponse(
    string Name,
    string Status,
    string Summary,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? LastRestartAt);

/// <summary>One ticket the agent opened, so the queue is readable without a run transcript.</summary>
public sealed record IncidentTicketResponse(
    Guid Id,
    string Reference,
    string Service,
    string Severity,
    string Summary,
    string Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAt);

public static class EndpointExtensions
{
    /// <summary>
    /// The non-agent surfaces: an ACL-enforced runbook search (also used as a tool) and the audit
    /// trail. Agent runs and approvals live in <see cref="AgentEndpoints"/>.
    /// </summary>
    public static IEndpointRouteBuilder MapKnowledgeApi(this IEndpointRouteBuilder app)
    {
        var api = app.MapGroup("/api").RequireAuthorization("Employee");

        api.MapGet("/runbooks/search", async (string? q, int? limit, ClaimsPrincipal user,
            IRunbookSearch runbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(q))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["q"] = [$"Search text must be between {RunbookSearch.MinQueryLength} and {RunbookSearch.MaxQueryLength} characters."]
                });

            var scope = RequestScope.From(user);
            var result = await runbooks.SearchAsync(q, scope, limit, ct);
            // Record who asked what was retrieved, counts only; passage text never reaches the log.
            await audit.RecordAsync(scope.TenantId, RequestScope.Subject(user), "runbooks.search", "runbook",
                null, $"passages={result.Passages.Count};rejected={result.RejectedCandidates}", http.TraceIdentifier, ct);
            return Results.Ok(new RunbookSearchResponse(result.Passages, result.RetrievedCandidates, result.RejectedCandidates));
        }).RequireRateLimiting("search");

        // The ticket queue the agent writes to, tenant-scoped and newest first. A resolved ticket
        // keeps who closed it and when, so the history explains an empty open queue.
        api.MapGet("/incidents", async (string? service, string? status, int? take, ClaimsPrincipal user,
            IIncidentTicketStore tickets, CancellationToken ct) =>
        {
            var requested = string.IsNullOrWhiteSpace(status) ? "open" : status.Trim().ToLowerInvariant();
            if (requested is not ("open" or "resolved" or "all"))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["status"] = ["Status must be 'open', 'resolved' or 'all'."]
                });

            var tenant = RequestScope.Tenant(user);
            var filter = string.IsNullOrWhiteSpace(service) ? null : service.Trim();
            var listed = await tickets.ListAsync(tenant, filter, requested == "all" ? null : requested,
                Math.Clamp(take ?? 100, 1, 200), ct);
            return Results.Ok(listed.Select(ToResponse));
        });

        // The catalog the health tool reads, so a person can see the same state the agent saw.
        api.MapGet("/services", async (ClaimsPrincipal user, IServiceHealthStore services,
            CancellationToken ct) =>
        {
            var listed = await services.ListAsync(RequestScope.Tenant(user), ct);
            return Results.Ok(listed
                .OrderBy(service => service.Name, StringComparer.OrdinalIgnoreCase)
                .Select(service => new ServiceHealthResponse(
                    service.Name, service.Status, service.Summary, service.UpdatedAt, service.LastRestartAt)));
        });

        var admin = app.MapGroup("/api/admin").RequireAuthorization("Administrator");

        admin.MapGet("/audit", async (int? take, ClaimsPrincipal user, IAuditLog audit, CancellationToken ct) =>
            Results.Ok(await audit.ListAsync(RequestScope.Tenant(user), Math.Clamp(take ?? 100, 1, 200), ct)));

        // Closing an incident is an operational act with consequences, so it stays with the tenant
        // administrator and names them in the audit trail.
        admin.MapPost("/incidents/{id:guid}/resolve",
            async (Guid id, ClaimsPrincipal user, IIncidentTicketStore tickets, IAuditLog audit,
                TimeProvider clock, HttpContext http, CancellationToken ct) =>
            {
                var tenant = RequestScope.Tenant(user);
                var subject = RequestScope.Subject(user);
                var resolved = await tickets.ResolveAsync(id, tenant, subject, clock.GetUtcNow(), ct);
                if (resolved is null)
                    return Results.Problem("No open incident ticket with that id exists in this tenant.",
                        statusCode: StatusCodes.Status404NotFound);

                await audit.RecordAsync(tenant, subject, "incident.resolve", "incident-ticket",
                    resolved.Id.ToString(),
                    $"reference={resolved.Reference};service={resolved.Service};status=resolved",
                    http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(resolved));
            });

        return app;
    }

    private static IncidentTicketResponse ToResponse(IncidentTicket ticket) => new(
        ticket.Id, ticket.Reference, ticket.Service, ticket.Severity, ticket.Summary,
        ticket.Status, ticket.CreatedBy, ticket.CreatedAt, ticket.ResolvedBy, ticket.ResolvedAt);
}
