using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

/// <summary>
/// Administrator document management. Upload accepts the same formats the ingestion worker does and
/// grants are read-only: the API is authoritative, this page only renders and posts to it.
/// </summary>
[Authorize]
public sealed class DocumentsModel(ApiClient api) : PageModel
{
    [BindProperty]
    public IFormFile? Upload { get; set; }

    [BindProperty]
    public string? Department { get; set; }

    public IReadOnlyList<AdminDocumentDto> Documents { get; private set; } = [];
    public int TotalCount { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");

    public Task<IActionResult> OnGetAsync(string? query, CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Task.FromResult<IActionResult>(Forbid());
        return LoadAsync(query, cancellationToken);
    }

    public async Task<IActionResult> OnPostUploadAsync(string? query, CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();
        if (Upload is null || Upload.Length == 0)
        {
            ErrorMessage = "Choose a document to upload.";
            return await LoadAsync(query, cancellationToken);
        }

        try
        {
            await using var content = Upload.OpenReadStream();
            await api.UploadDocumentAsync(content, Upload.FileName, Upload.ContentType, Department, cancellationToken);
            TempData["Message"] = $"{Upload.FileName} accepted for ingestion.";
            return RedirectToPage("/Documents");
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            return await LoadAsync(query, cancellationToken);
        }
    }

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();
        try
        {
            await api.DeleteDocumentAsync(id, cancellationToken);
            TempData["Message"] = "Document deleted and its vector points are being removed.";
            return RedirectToPage("/Documents");
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage("/Documents");
        }
    }

    public async Task<IActionResult> OnPostGrantsAsync(
        Guid id, string? users, string? groups, string? roles, CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();
        var grants = new List<DocumentGrantDto>();
        Add(grants, "user", users);
        Add(grants, "group", groups);
        Add(grants, "role", roles);

        try
        {
            await api.ReplaceGrantsAsync(id, grants, cancellationToken);
            TempData["Message"] = "Grants replaced. The vector index follows through the outbox.";
            return RedirectToPage("/Documents");
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage("/Documents");
        }
    }

    public static string Join(IEnumerable<DocumentGrantDto> grants, string type) =>
        string.Join(", ", grants.Where(grant => grant.PrincipalType == type).Select(grant => grant.PrincipalId));

    private async Task<IActionResult> LoadAsync(string? query, CancellationToken cancellationToken)
    {
        try
        {
            var page = await api.ListDocumentsAsync(query, cancellationToken);
            Documents = page.Items;
            TotalCount = page.TotalCount;
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
        }

        return Page();
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);

    private static void Add(List<DocumentGrantDto> grants, string type, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        foreach (var principal in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (principal.Length <= 256 && grants.All(grant => grant.PrincipalType != type || grant.PrincipalId != principal))
                grants.Add(new DocumentGrantDto(type, principal));
        }
    }
}
