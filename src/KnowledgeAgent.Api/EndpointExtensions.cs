using System.Security.Claims;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Runbooks;

namespace KnowledgeAgent.Api;

public sealed record RunbookSearchResponse(
    IReadOnlyList<RunbookPassage> Passages,
    int RetrievedCandidates,
    int RejectedCandidates);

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

        var admin = app.MapGroup("/api/admin").RequireAuthorization("Administrator");

        admin.MapGet("/audit", async (int? take, ClaimsPrincipal user, IAuditLog audit, CancellationToken ct) =>
            Results.Ok(await audit.ListAsync(RequestScope.Tenant(user), Math.Clamp(take ?? 100, 1, 200), ct)));

        return app;
    }
}
