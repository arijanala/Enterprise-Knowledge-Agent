using System.Security.Claims;
using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using Microsoft.AspNetCore.Mvc;

namespace KnowledgeAgent.Api;

public sealed record GrantRequest(string PrincipalType, string PrincipalId);

public sealed record ReplaceGrantsRequest(IReadOnlyList<GrantRequest>? Grants);

public sealed record DocumentGrantResponse(string PrincipalType, string PrincipalId);

public sealed record AdminDocumentResponse(
    Guid Id,
    string Name,
    string Department,
    string State,
    string? ContentType,
    long SizeBytes,
    DateTimeOffset CreatedAt,
    string? FailureReason,
    IReadOnlyList<DocumentGrantResponse> Grants,
    int Attempts,
    string? ContentHash,
    DateTimeOffset? UpdatedAt,
    DateTimeOffset? ProcessingStartedAt);

public sealed record AdminDocumentPageResponse(IReadOnlyList<AdminDocumentResponse> Items, int TotalCount);

/// <summary>A principal a grant in the tenant names, offered for picking a subject to explain.</summary>
public sealed record PrincipalSummaryResponse(string PrincipalType, string PrincipalId, int GrantCount)
{
    public static PrincipalSummaryResponse From(PrincipalSummary principal) => new(
        principal.PrincipalType.ToString().ToLowerInvariant(), principal.PrincipalId, principal.GrantCount);
}

public sealed record GrantCheckResponse(
    string PrincipalType,
    string PrincipalId,
    bool AppliesToDocument,
    bool GrantsRead,
    bool MatchesPrincipal,
    bool Counts);

/// <summary>A read decision for a hypothetical reader, with the reasoning behind it.</summary>
public sealed record AccessCheckResponse(
    Guid DocumentId,
    string DocumentName,
    string DocumentState,
    bool Retrievable,
    string Subject,
    IReadOnlyList<string> Groups,
    IReadOnlyList<string> Roles,
    bool Allowed,
    string Reason,
    IReadOnlyList<GrantCheckResponse> Grants);

public static class DocumentEndpoints
{
    /// <summary>
    /// Administrator document management. Upload goes through the same durable ingestion path as the
    /// seeded corpus, and grant replacement uses the transactional outbox, so the vector index can
    /// never drift from the relational ACL for longer than one outbox retry.
    /// </summary>
    public static IEndpointRouteBuilder MapDocumentApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/documents").RequireAuthorization("Administrator");

        admin.MapGet("", async (string? query, int? skip, int? take, ClaimsPrincipal user,
            DocumentAdminService documents, CancellationToken ct) =>
        {
            var page = await documents.ListAsync(RequestScope.Tenant(user), query, skip, take, ct);
            return Results.Ok(new AdminDocumentPageResponse(page.Items.Select(ToResponse).ToArray(), page.TotalCount));
        });

        admin.MapPost("", async (HttpRequest request, ClaimsPrincipal user, DocumentAdminService documents,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            if (!request.HasFormContentType)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["file"] = ["Send the document as multipart/form-data."]
                });

            var form = await request.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["file"] = ["A non-empty file is required."]
                });

            var tenant = RequestScope.Tenant(user);
            var subject = RequestScope.Subject(user);
            var displayName = RequestScope.DisplayName(user);
            await using var content = file.OpenReadStream();
            try
            {
                var uploaded = await documents.UploadAsync(tenant, file.FileName, form["department"],
                    file.ContentType, content, file.Length, ct);
                await audit.RecordAsync(tenant, subject, displayName, "document.upload", "document",
                    uploaded.Document.Id.ToString(), $"state={uploaded.Document.State}", http.TraceIdentifier, ct);
                return Results.Created($"/api/admin/documents/{uploaded.Document.Id}", ToResponse(uploaded));
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [ex.Message] });
            }
        }).DisableAntiforgery();

        // One document with its ingestion lifecycle, so a stuck document can be diagnosed without
        // reading the worker's logs.
        admin.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal user, DocumentAdminService documents,
            CancellationToken ct) =>
        {
            var document = await documents.GetAsync(id, RequestScope.Tenant(user), ct);
            return document is null ? Results.NotFound() : Results.Ok(ToResponse(document));
        });

        admin.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, DocumentAdminService documents,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            try
            {
                await documents.DeleteAsync(id, tenant, ct);
                await audit.RecordAsync(tenant, RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "document.delete", "document", id.ToString(), "state=deleting", http.TraceIdentifier, ct);
                return Results.NoContent();
            }
            catch (ResourceNotFoundException)
            {
                return Results.NotFound();
            }
        });

        admin.MapGet("/{id:guid}/grants", async (Guid id, ClaimsPrincipal user, DocumentAdminService documents,
            CancellationToken ct) =>
        {
            var document = await documents.GetAsync(id, RequestScope.Tenant(user), ct);
            return document is null
                ? Results.NotFound()
                : Results.Ok(document.Grants.Select(ToResponse).ToArray());
        });

        admin.MapPut("/{id:guid}/grants", async (Guid id, ReplaceGrantsRequest body, ClaimsPrincipal user,
            DocumentAdminService documents, IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var grants = new List<DocumentGrant>();
            foreach (var grant in body.Grants ?? [])
            {
                if (!Enum.TryParse<PrincipalType>(grant.PrincipalType, ignoreCase: true, out var type))
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["grants"] = [$"Unknown principal type '{grant.PrincipalType}'."]
                    });
                if (string.IsNullOrWhiteSpace(grant.PrincipalId) || grant.PrincipalId.Length > 256)
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["grants"] = ["Each grant needs a principal id of 256 characters or fewer."]
                    });
                grants.Add(new DocumentGrant(id, type, grant.PrincipalId.Trim(), PermissionLevel.Read));
            }

            var tenant = RequestScope.Tenant(user);
            try
            {
                var updated = await documents.ReplaceGrantsAsync(id, tenant, grants, ct);
                await audit.RecordAsync(tenant, RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "document.grants", "document", id.ToString(), $"grants={updated.Grants.Count}", http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(updated));
            }
            catch (ResourceNotFoundException)
            {
                return Results.NotFound();
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["grants"] = [ex.Message] });
            }
        });

        // Explains why a reader can or cannot retrieve a document. Read-only diagnostics for a
        // tenant administrator: it evaluates supplied identity claims and never widens access.
        admin.MapGet("/{id:guid}/access", async (Guid id, string? subject, string? groups, string? roles,
            ClaimsPrincipal user, DocumentAdminService documents, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(subject) || subject.Length > 256)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["subject"] = ["A subject id of 256 characters or fewer is required."]
                });

            var groupList = Split(groups);
            var roleList = Split(roles);
            if (groupList is null || roleList is null)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["groups"] = ["Send at most 50 groups and roles, each up to 256 characters."]
                });

            var tenant = RequestScope.Tenant(user);
            var document = await documents.GetAsync(id, tenant, ct);
            if (document is null) return Results.NotFound();

            // Administrator bypass is deliberately not applied: the question is what a normal
            // reader sees, which is what a support conversation is about.
            var reader = new AccessScope(tenant, new HashSet<string> { subject.Trim() },
                groupList.ToHashSet(StringComparer.Ordinal), roleList.ToHashSet(StringComparer.Ordinal),
                IsAdministrator: false);
            var decision = reader.Explain(document.Document, document.Grants);

            return Results.Ok(new AccessCheckResponse(
                document.Document.Id, document.Document.Name, document.Document.State.ToString(),
                document.Document.IsRetrievable, subject.Trim(), groupList, roleList,
                decision.Allowed, decision.Reason,
                decision.Grants.Select(check => new GrantCheckResponse(
                    check.Grant.PrincipalType.ToString().ToLowerInvariant(), check.Grant.PrincipalId,
                    check.AppliesToDocument, check.GrantsRead, check.MatchesPrincipal, check.Counts)).ToArray()));
        });

        // Principals named by grants in the tenant, so an administrator can pick a subject instead of
        // pasting an id from the token. Tenant-scoped and derived from grants, so it never exposes an
        // identity the corpus does not already mention.
        app.MapGroup("/api/admin").RequireAuthorization("Administrator")
            .MapGet("/principals", async (string? q, int? take, ClaimsPrincipal user,
                DocumentAdminService documents, CancellationToken ct) =>
            {
                if (q is { Length: > 128 })
                    return Results.ValidationProblem(new Dictionary<string, string[]>
                    {
                        ["q"] = ["A query of 128 characters or fewer is required."]
                    });

                var principals = await documents.ListPrincipalsAsync(RequestScope.Tenant(user), q, take, ct);
                return Results.Ok(principals.Select(PrincipalSummaryResponse.From).ToArray());
            });

        return app;
    }

    /// <summary>Splits a comma-separated principal list, or null when the input is unreasonable.</summary>
    private static IReadOnlyList<string>? Split(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return [];
        var items = value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length > 50 || items.Any(item => item.Length > 256)) return null;
        return items.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static AdminDocumentResponse ToResponse(ManagedDocument managed) => new(
        managed.Document.Id, managed.Document.Name, managed.Document.Department,
        managed.Document.State.ToString(), managed.Document.ContentType, managed.Document.SizeBytes,
        managed.Document.CreatedAt, managed.Document.FailureReason,
        managed.Grants.Select(ToResponse).ToArray(),
        managed.Document.Attempts, managed.Document.ContentHash,
        managed.Document.UpdatedAt, managed.Document.ProcessingStartedAt);

    private static DocumentGrantResponse ToResponse(DocumentGrant grant) =>
        new(grant.PrincipalType.ToString().ToLowerInvariant(), grant.PrincipalId);
}
