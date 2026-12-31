using System.Security.Claims;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Api;

public sealed record PlaybookApprovalExpectationRequest(string Tool, string Mode);
public sealed record PlaybookVerificationStepRequest(string Tool, string Evidence);

public sealed record PlaybookRequest(
    string Name,
    string Service,
    string GoalTemplate,
    string[]? AllowedTools,
    string[]? RequiredEvidenceSources,
    PlaybookApprovalExpectationRequest[]? ApprovalExpectations,
    PlaybookVerificationStepRequest[]? VerificationSteps);

public sealed record PlaybookResponse(
    Guid Id,
    string Name,
    int Version,
    string Service,
    string GoalTemplate,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> RequiredEvidenceSources,
    IReadOnlyList<PlaybookApprovalExpectationRequest> ApprovalExpectations,
    IReadOnlyList<PlaybookVerificationStepRequest> VerificationSteps,
    string Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PublishedAt,
    string? PublishedBy,
    DateTimeOffset? RetiredAt,
    string? ValidationSummary);

public sealed record PlaybookValidationResponse(
    bool Valid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Checks);

public sealed record PlaybookDryRunResponse(
    bool SafeToPublish,
    bool WritesExecuted,
    string ResolvedGoal,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> ForbiddenTools,
    IReadOnlyList<string> RequiredEvidenceSources,
    IReadOnlyList<string> ApprovalRequiredTools,
    IReadOnlyList<string> VerificationTools,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Checks);

public sealed record PlaybookToolResponse(string Name, bool RequiresApproval, bool GloballyAllowed, string Description);

public static class PlaybookEndpoints
{
    public static IEndpointRouteBuilder MapPlaybookApi(this IEndpointRouteBuilder app)
    {
        var employee = app.MapGroup("/api/agent/playbooks").RequireAuthorization("Employee");

        employee.MapGet("", async (ClaimsPrincipal user, PlaybookService playbooks, CancellationToken ct) =>
        {
            var list = await playbooks.ListAsync(RequestScope.Tenant(user), publishedOnly: true, ct);
            return Results.Ok(list.Select(ToResponse).ToArray());
        });

        employee.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, PlaybookService playbooks,
            CancellationToken ct) =>
        {
            var playbook = await playbooks.GetAsync(id, RequestScope.Tenant(user), ct);
            if (playbook is null || playbook.Status != PlaybookStatus.Published) return Results.NotFound();
            return Results.Ok(ToResponse(playbook));
        });

        employee.MapPost("/{id:guid}/runs", async (Guid id, ClaimsPrincipal user,
            PlaybookService playbooks, IAgentRunner runner, IAgentRunQueue queue,
            IOptions<AgentOptions> agentOptions, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var scope = RequestScope.From(user);
            var subject = RequestScope.Subject(user);
            var displayName = RequestScope.DisplayName(user);
            var snapshot = await playbooks.ResolvePublishedAsync(id, scope.TenantId, ct);
            if (snapshot is null)
                return Results.Problem("No published playbook with that id exists in this tenant.",
                    statusCode: StatusCodes.Status404NotFound);
            try
            {
                var command = new StartAgentRun(snapshot.ResolveGoal(), snapshot, displayName);
                var queued = agentOptions.Value.QueueRuns;
                var run = queued
                    ? await queue.EnqueueAsync(command, subject, scope, ct)
                    : await runner.StartAsync(command, subject, scope, ct);
                await audit.RecordAsync(scope.TenantId, subject, displayName, "agent.run.start", "agent-run", run.Id.ToString(),
                    $"status={run.Status};steps={run.StepsUsed};playbook={snapshot.Name};version={snapshot.Version}",
                    http.TraceIdentifier, ct);
                return queued
                    ? Results.Accepted($"/api/agent/runs/{run.Id}", ToRunResponse(run))
                    : Results.Created($"/api/agent/runs/{run.Id}", ToRunResponse(run));
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["playbook"] = [ex.Message]
                });
            }
        }).RequireRateLimiting("agent");

        var admin = app.MapGroup("/api/admin/playbooks").RequireAuthorization("Administrator");

        admin.MapGet("", async (ClaimsPrincipal user, PlaybookService playbooks, CancellationToken ct) =>
        {
            var list = await playbooks.ListAsync(RequestScope.Tenant(user), publishedOnly: false, ct);
            return Results.Ok(list.Select(ToResponse).ToArray());
        });

        admin.MapGet("/tools", (IToolRegistry tools, IOptions<AgentOptions> agentOptions) =>
            Results.Ok(tools.List()
                .OrderBy(tool => tool.Name, StringComparer.OrdinalIgnoreCase)
                .Select(tool => new PlaybookToolResponse(tool.Name, tool.RequiresApproval,
                    ToolPolicy.IsAllowed(agentOptions.Value, tool.Name), tool.Description))
                .ToArray()));

        admin.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, PlaybookService playbooks,
            CancellationToken ct) =>
        {
            var playbook = await playbooks.GetAsync(id, RequestScope.Tenant(user), ct);
            return playbook is null ? Results.NotFound() : Results.Ok(ToResponse(playbook));
        });

        admin.MapPost("", async (PlaybookRequest body, ClaimsPrincipal user, PlaybookService playbooks,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var draft = ToDraft(body);
                var (created, _) = await playbooks.CreateDraftAsync(
                    RequestScope.Tenant(user), RequestScope.Subject(user), draft, ct);
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "playbook.create", "playbook", created!.Id.ToString(),
                    $"name={created.Name};version={created.Version};status=draft", http.TraceIdentifier, ct);
                return Results.Created($"/api/admin/playbooks/{created.Id}", ToResponse(created));
            }
            catch (ConflictException ex)
            {
                return Conflict(ex.Message, http);
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["playbook"] = [ex.Message] });
            }
        });

        admin.MapPut("/{id:guid}", async (Guid id, PlaybookRequest body, ClaimsPrincipal user,
            PlaybookService playbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var updated = await playbooks.UpdateDraftAsync(id, RequestScope.Tenant(user), ToDraft(body), ct);
                if (updated is null) return Results.NotFound();
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "playbook.update", "playbook", updated.Id.ToString(),
                    $"name={updated.Name};version={updated.Version};status=draft", http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(updated));
            }
            catch (ConflictException ex)
            {
                return Conflict(ex.Message, http);
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["playbook"] = [ex.Message] });
            }
        });

        admin.MapPost("/{id:guid}/new-version", async (Guid id, ClaimsPrincipal user,
            PlaybookService playbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var draft = await playbooks.CreateNewVersionDraftAsync(
                    id, RequestScope.Tenant(user), RequestScope.Subject(user), ct);
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "playbook.newversion", "playbook", draft.Id.ToString(),
                    $"name={draft.Name};version={draft.Version};status=draft", http.TraceIdentifier, ct);
                return Results.Created($"/api/admin/playbooks/{draft.Id}", ToResponse(draft));
            }
            catch (ResourceNotFoundException)
            {
                return Results.NotFound();
            }
            catch (ConflictException ex)
            {
                return Conflict(ex.Message, http);
            }
        });

        admin.MapPost("/{id:guid}/validate", async (Guid id, ClaimsPrincipal user,
            PlaybookService playbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var result = await playbooks.ValidateAsync(id, RequestScope.Tenant(user), ct);
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "playbook.validate", "playbook", id.ToString(),
                    $"valid={result.Valid};errors={result.Errors.Count}", http.TraceIdentifier, ct);
                return Results.Ok(ToValidationResponse(result));
            }
            catch (ResourceNotFoundException)
            {
                return Results.NotFound();
            }
        });

        admin.MapPost("/{id:guid}/dry-run", async (Guid id, ClaimsPrincipal user,
            PlaybookService playbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var preview = await playbooks.PreviewAsync(id, RequestScope.Tenant(user), ct);
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "playbook.dryrun", "playbook", id.ToString(),
                    $"safe={preview.SafeToPublish};writes=0;errors={preview.Errors.Count}", http.TraceIdentifier, ct);
                return Results.Ok(new PlaybookDryRunResponse(
                    preview.SafeToPublish, preview.WritesExecuted, preview.ResolvedGoal,
                    preview.AllowedTools, preview.ForbiddenTools, preview.RequiredEvidenceSources,
                    preview.ApprovalRequiredTools, preview.VerificationTools, preview.Errors, preview.Checks));
            }
            catch (ResourceNotFoundException)
            {
                return Results.NotFound();
            }
        });

        admin.MapPost("/{id:guid}/publish", async (Guid id, ClaimsPrincipal user,
            PlaybookService playbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            try
            {
                var result = await playbooks.PublishAsync(id, RequestScope.Tenant(user), RequestScope.Subject(user), ct);
                if (!result.Valid)
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["playbook"] = result.Errors.ToArray()
                    });
                var published = await playbooks.GetAsync(id, RequestScope.Tenant(user), ct);
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "playbook.publish", "playbook", id.ToString(),
                    $"name={published?.Name};version={published?.Version};status=published",
                    http.TraceIdentifier, ct);
                return Results.Ok(published is null ? null : ToResponse(published));
            }
            catch (ResourceNotFoundException)
            {
                return Results.NotFound();
            }
            catch (ConflictException ex)
            {
                return Conflict(ex.Message, http);
            }
        });

        admin.MapPost("/{id:guid}/retire", async (Guid id, ClaimsPrincipal user,
            PlaybookService playbooks, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var retired = await playbooks.RetireAsync(id, RequestScope.Tenant(user), ct);
            if (!retired) return Results.NotFound();
            await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                "playbook.retire", "playbook", id.ToString(), "status=retired", http.TraceIdentifier, ct);
            var updated = await playbooks.GetAsync(id, RequestScope.Tenant(user), ct);
            return updated is null ? Results.NotFound() : Results.Ok(ToResponse(updated));
        });

        admin.MapPost("/starter", async (ClaimsPrincipal user, PlaybookService playbooks,
            PlaybookValidator validator, IPlaybookStore store, TimeProvider clock,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            var existing = await store.ListAsync(tenant, publishedOnly: false, ct);
            var starter = PlaybookService.Starter(tenant, RequestScope.Subject(user), clock.GetUtcNow());
            var starterDisplayName = RequestScope.DisplayName(user);
            var validation = validator.Validate(starter);
            if (!validation.Valid)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["playbook"] = validation.Errors.ToArray()
                });
            if (existing.Any(p => string.Equals(p.Name, starter.Name, StringComparison.OrdinalIgnoreCase)))
                starter = starter with
                {
                    Name = starter.Name,
                    Version = await store.NextVersionAsync(tenant, starter.Name, ct)
                };
            var created = await store.CreateDraftAsync(starter, ct);
            await audit.RecordAsync(tenant, RequestScope.Subject(user), starterDisplayName, "playbook.create", "playbook",
                created.Id.ToString(), $"name={created.Name};version={created.Version};status=draft",
                http.TraceIdentifier, ct);
            return Results.Created($"/api/admin/playbooks/{created.Id}", ToResponse(created));
        });

        return app;
    }

    private static PlaybookRecord ToDraft(PlaybookRequest body) => new(
        Guid.Empty, string.Empty, body.Name ?? string.Empty, 0, body.Service ?? string.Empty,
        body.GoalTemplate ?? string.Empty,
        body.AllowedTools ?? [],
        body.RequiredEvidenceSources ?? [],
        (body.ApprovalExpectations ?? []).Select(e => new PlaybookApprovalExpectation(e.Tool ?? string.Empty, e.Mode ?? string.Empty)).ToArray(),
        (body.VerificationSteps ?? []).Select(s => new PlaybookVerificationStep(s.Tool ?? string.Empty, s.Evidence ?? string.Empty)).ToArray(),
        PlaybookStatus.Draft, string.Empty, default, default);

    private static PlaybookResponse ToResponse(PlaybookRecord p) => new(
        p.Id, p.Name, p.Version, p.Service, p.GoalTemplate,
        p.AllowedTools, p.RequiredEvidenceSources,
        p.ApprovalExpectations.Select(e => new PlaybookApprovalExpectationRequest(e.Tool, e.Mode)).ToArray(),
        p.VerificationSteps.Select(s => new PlaybookVerificationStepRequest(s.Tool, s.Evidence)).ToArray(),
        p.Status.ToString(), p.CreatedBy, p.CreatedAt, p.UpdatedAt,
        p.PublishedAt, p.PublishedBy, p.RetiredAt, p.ValidationSummary);

    private static PlaybookValidationResponse ToValidationResponse(PlaybookValidationResult result) =>
        new(result.Valid, result.Errors, result.Checks);

    private static AgentRunResponse ToRunResponse(AgentRun run) => new(
        run.Id, run.Status.ToString(), run.Goal, run.Answer, run.FailureReason, run.StepsUsed, run.MaxSteps,
        run.CreatedBy, run.CreatedAt, run.CompletedAt, run.SharedGroups ?? [],
        run.Model, run.PlaybookId, run.PlaybookName, run.PlaybookVersion,
        run.Playbook is null ? null : PlaybookService.SnapshotJson(run.Playbook),
        run.CreatedByDisplayName);

    private static IResult Conflict(string detail, HttpContext http) =>
        Results.Conflict(new ProblemDetails
        {
            Status = StatusCodes.Status409Conflict,
            Title = "Conflict",
            Detail = detail,
            Extensions = { ["traceId"] = http.TraceIdentifier }
        });
}
