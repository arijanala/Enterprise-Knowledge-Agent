using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

/// <summary>
/// Answers the most common support question: why can this person not retrieve this document? The
/// verdict and its reason come from the API, which evaluates the same ACL the retrieval path uses.
/// </summary>
[Authorize]
public sealed class DocumentAccessModel(ApiClient api) : PageModel
{
    /// <summary>How many known principals the picker loads before the filter has to narrow it.</summary>
    public const int PrincipalLimit = 100;

    [BindProperty(SupportsGet = true)]
    public Guid Id { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Subject { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Groups { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Roles { get; set; }

    /// <summary>Filter over the tenant's known principals, not over the reader being explained.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    public AdminDocumentDto? Document { get; private set; }
    public IReadOnlyList<PrincipalDto> Principals { get; private set; } = [];
    public AccessCheckDto? Result { get; private set; }
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();

        try
        {
            Document = await api.GetDocumentAsync(Id, cancellationToken);
            if (Document is not null)
            {
                Principals = await api.ListPrincipalsAsync(Q, PrincipalLimit, cancellationToken);
                if (!string.IsNullOrWhiteSpace(Subject))
                {
                    Result = await api.CheckDocumentAccessAsync(
                        Id, Subject.Trim(), Groups, Roles, cancellationToken);
                }
            }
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

    /// <summary>Grant principals, offered as hints so an admin does not have to retype exact values.</summary>
    public IEnumerable<string> PrincipalHints(string type) =>
        Document?.Grants.Where(grant => grant.PrincipalType == type).Select(grant => grant.PrincipalId) ?? [];

    /// <summary>
    /// Picking a principal fills the field the token would carry it in: a user becomes the subject,
    /// a group or role is appended to the corresponding claim list. Other fields are preserved.
    /// </summary>
    public string? PickSubject(PrincipalDto principal) =>
        principal.PrincipalType == "user" ? principal.PrincipalId : Subject;

    public string? PickGroups(PrincipalDto principal) =>
        principal.PrincipalType == "group" ? Append(Groups, principal.PrincipalId) : Groups;

    public string? PickRoles(PrincipalDto principal) =>
        principal.PrincipalType == "role" ? Append(Roles, principal.PrincipalId) : Roles;

    public static string PickLabel(PrincipalDto principal) => principal.PrincipalType switch
    {
        "user" => "Use as subject",
        "group" => "Add group",
        _ => "Add role"
    };

    private static string? Append(string? existing, string value)
    {
        var items = (existing ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Append(value)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        return string.Join(", ", items);
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
