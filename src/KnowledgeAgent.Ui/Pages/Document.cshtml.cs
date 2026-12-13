using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

/// <summary>
/// One document's ingestion lifecycle. The corpus table can only show a badge; this page shows the
/// attempt count, timestamps and failure reason that explain why a document is or is not retrievable.
/// </summary>
[Authorize]
public sealed class DocumentModel(ApiClient api) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid Id { get; set; }

    public AdminDocumentDto? Document { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();

        try
        {
            Document = await api.GetDocumentAsync(Id, cancellationToken);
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

        return Document is null ? NotFound() : Page();
    }

    /// <summary>
    /// Where the document sits in the pipeline. Failed and Deleting are terminal for retrieval, so
    /// the stage list marks them rather than pretending the document is still on its way to Ready.
    /// </summary>
    public string StageClass(string stage)
    {
        var state = Document?.State;
        if (state is null or "Failed" or "Deleting") return "muted";

        return stage switch
        {
            "Pending" => state == "Pending" ? "" : "muted",
            "Processing" => state == "Processing" ? "" : state == "Ready" ? "badge-ok" : "muted",
            _ => state == "Ready" ? "badge-ok" : "muted"
        };
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
