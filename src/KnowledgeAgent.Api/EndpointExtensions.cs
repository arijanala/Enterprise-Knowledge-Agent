using System.Security.Claims;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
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

/// <summary>
/// The incident list with an explicit data source and state. <c>Source</c> is <c>local</c> or
/// <c>external</c>; <c>Status</c> is <c>ok</c>, <c>unavailable</c> (external ticketing enabled but
/// the read failed) or <c>unsupported</c> (external ticketing cannot serve the requested filter).
/// The shape is fixed so the UI never has to infer the source from ticket contents.
/// </summary>
public sealed record IncidentListResponse(
    string Source,
    string Status,
    string? Message,
    IReadOnlyList<IncidentTicketResponse> Tickets);

/// <summary>One incident ticket. Local tickets have an id and can be resolved; external ones cannot.</summary>
public sealed record IncidentTicketResponse(
    string Source,
    Guid? Id,
    string Reference,
    string Service,
    string Severity,
    string Summary,
    string Status,
    string? CreatedBy,
    DateTimeOffset? CreatedAt,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAt,
    bool CanResolve,
    string? CreatedByDisplayName = null,
    string? ResolvedByDisplayName = null);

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
            await audit.RecordAsync(scope.TenantId, RequestScope.Subject(user), RequestScope.DisplayName(user),
                "runbooks.search", "runbook", null,
                $"passages={result.Passages.Count};rejected={result.RejectedCandidates}", http.TraceIdentifier, ct);
            return Results.Ok(new RunbookSearchResponse(result.Passages, result.RetrievedCandidates, result.RejectedCandidates));
        }).RequireRateLimiting("search");

        // The ticket queue the agent writes to, tenant-scoped and newest first. A resolved ticket
        // keeps who closed it and when, so the history explains an empty open queue. When external
        // ticketing is enabled the list comes from that adapter only; an outage is reported as
        // unavailable and never filled with local rows.
        api.MapGet("/incidents", async (string? service, string? status, int? take, ClaimsPrincipal user,
            IIncidentTicketStore tickets, ITicketReader ticketing, CancellationToken ct) =>
        {
            var requested = string.IsNullOrWhiteSpace(status) ? "open" : status.Trim().ToLowerInvariant();
            if (requested is not ("open" or "resolved" or "all"))
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["status"] = ["Status must be 'open', 'resolved' or 'all'."]
                });

            var tenant = RequestScope.Tenant(user);
            var filter = string.IsNullOrWhiteSpace(service) ? null : service.Trim();
            var limit = Math.Clamp(take ?? 100, 1, 200);

            if (ticketing.Enabled)
            {
                // The external adapter reads open tickets only. Refuse to relabel another filter's
                // result instead of ignoring the filter or falling back to local rows.
                if (requested != "open")
                    return Results.Ok(new IncidentListResponse(ExternalSource, UnsupportedStatus,
                        "The external ticketing source lists open tickets only. Use the configured " +
                        "ticketing system to see resolved or all tickets.", []));

                var external = await ticketing.ListOpenAsync(tenant, filter, ct);
                if (external is null)
                    return Results.Ok(new IncidentListResponse(ExternalSource, UnavailableStatus,
                        "The external ticketing system is unavailable. No local tickets are shown.", []));

                return Results.Ok(new IncidentListResponse(ExternalSource, OkStatus, null,
                    external.Take(limit).Select(ToResponse).ToArray()));
            }

            var listed = await tickets.ListAsync(tenant, filter, requested == "all" ? null : requested,
                limit, ct);
            return Results.Ok(new IncidentListResponse(LocalSource, OkStatus, null,
                listed.Select(ToResponse).ToArray()));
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
                var displayName = RequestScope.DisplayName(user);
                var resolved = await tickets.ResolveAsync(id, tenant, subject, clock.GetUtcNow(), ct, displayName);
                if (resolved is null)
                    return Results.Problem("No open incident ticket with that id exists in this tenant.",
                        statusCode: StatusCodes.Status404NotFound);

                await audit.RecordAsync(tenant, subject, displayName, "incident.resolve", "incident-ticket",
                    resolved.Id.ToString(),
                    $"reference={resolved.Reference};service={resolved.Service};status=resolved",
                    http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(resolved));
            });

        return app;
    }

    private const string LocalSource = "local";
    private const string ExternalSource = "external";
    private const string OkStatus = "ok";
    private const string UnavailableStatus = "unavailable";
    private const string UnsupportedStatus = "unsupported";

    private static IncidentTicketResponse ToResponse(IncidentTicket ticket) => new(
        LocalSource, ticket.Id, ticket.Reference, ticket.Service, ticket.Severity, ticket.Summary,
        ticket.Status, ticket.CreatedBy, ticket.CreatedAt, ticket.ResolvedBy, ticket.ResolvedAt,
        CanResolve: ticket.Status == "open", ticket.CreatedByDisplayName, ticket.ResolvedByDisplayName);

    private static IncidentTicketResponse ToResponse(TicketSummary ticket) => new(
        ExternalSource, null, ticket.Reference, ticket.Service, ticket.Severity, ticket.Summary,
        ticket.Status, null, ticket.CreatedAt, null, null, CanResolve: false);
}
