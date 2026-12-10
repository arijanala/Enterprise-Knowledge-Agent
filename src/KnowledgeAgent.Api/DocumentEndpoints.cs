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
    IReadOnlyList<DocumentGrantResponse> Grants);

public sealed record AdminDocumentPageResponse(IReadOnlyList<AdminDocumentResponse> Items, int TotalCount);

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
            await using var content = file.OpenReadStream();
            try
            {
                var uploaded = await documents.UploadAsync(tenant, file.FileName, form["department"],
                    file.ContentType, content, file.Length, ct);
                await audit.RecordAsync(tenant, subject, "document.upload", "document",
                    uploaded.Document.Id.ToString(), $"state={uploaded.Document.State}", http.TraceIdentifier, ct);
                return Results.Created($"/api/admin/documents/{uploaded.Document.Id}", ToResponse(uploaded));
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]> { ["file"] = [ex.Message] });
            }
        }).DisableAntiforgery();

        admin.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal user, DocumentAdminService documents,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var tenant = RequestScope.Tenant(user);
            try
            {
                await documents.DeleteAsync(id, tenant, ct);
                await audit.RecordAsync(tenant, RequestScope.Subject(user), "document.delete", "document",
                    id.ToString(), "state=deleting", http.TraceIdentifier, ct);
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
                await audit.RecordAsync(tenant, RequestScope.Subject(user), "document.grants", "document",
                    id.ToString(), $"grants={updated.Grants.Count}", http.TraceIdentifier, ct);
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

        return app;
    }

    private static AdminDocumentResponse ToResponse(ManagedDocument managed) => new(
        managed.Document.Id, managed.Document.Name, managed.Document.Department,
        managed.Document.State.ToString(), managed.Document.ContentType, managed.Document.SizeBytes,
        managed.Document.CreatedAt, managed.Document.FailureReason,
        managed.Grants.Select(ToResponse).ToArray());

    private static DocumentGrantResponse ToResponse(DocumentGrant grant) =>
        new(grant.PrincipalType.ToString().ToLowerInvariant(), grant.PrincipalId);
}
