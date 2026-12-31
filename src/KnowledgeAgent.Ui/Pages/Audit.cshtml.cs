using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize(Roles = "administrator")]
public sealed class AuditModel(ApiClient api) : PageModel
{
    /// <summary>The API accepts 1..200; a fixed set keeps the form simple and the query honest.</summary>
    public static readonly int[] PageSizes = [50, 100, 200];

    [BindProperty(SupportsGet = true)]
    public int Take { get; set; } = 100;

    [BindProperty(SupportsGet = true)]
    public string? Q { get; set; }

    public IReadOnlyList<AuditEntryDto> Entries { get; private set; } = [];
    public int LoadedCount { get; private set; }
    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Take = PageSizes.Contains(Take) ? Take : 100;

        IReadOnlyList<AuditEntryDto> loaded;
        try
        {
            loaded = await api.ListAuditAsync(Take, cancellationToken);
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            return Page();
        }

        LoadedCount = loaded.Count;
        // The endpoint returns the newest page only, so the filter narrows what is loaded above.
        var term = Q?.Trim();
        Entries = string.IsNullOrEmpty(term)
            ? loaded
            : loaded.Where(entry => Matches(entry, term)).ToArray();

        return Page();
    }

    private static bool Matches(AuditEntryDto entry, string term) =>
        Contains(entry.Action, term) ||
        Contains(entry.ActorId, term) ||
        Contains(entry.ActorDisplayName, term) ||
        Contains(ActorDisplay.Label(entry.ActorId, entry.ActorDisplayName), term) ||
        Contains(entry.ResourceType, term) ||
        Contains(entry.ResourceId, term) ||
        Contains(entry.Detail, term) ||
        Contains(entry.CorrelationId, term);

    private static bool Contains(string? value, string term) =>
        value is not null && value.Contains(term, StringComparison.OrdinalIgnoreCase);

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
