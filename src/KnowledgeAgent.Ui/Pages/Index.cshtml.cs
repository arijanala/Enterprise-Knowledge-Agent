using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[AllowAnonymous]
public sealed class IndexModel(ApiClient api) : PageModel
{
    /// <summary>A run's statuses; the API validates whatever value arrives.</summary>
    public static readonly string[] Statuses =
        ["Queued", "Running", "WaitingForApproval", "Completed", "Failed", "Cancelled"];

    /// <summary>How many runs one page of the history shows.</summary>
    public const int PageSize = 20;

    /// <summary>One-based page of the history, newest first; filters are kept across pages.</summary>
    public int PageIndex { get; private set; } = 1;

    [BindProperty]
    public string Goal { get; set; } = "";

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateOnly? From { get; set; }

    [BindProperty(SupportsGet = true)]
    public DateOnly? To { get; set; }

    public IReadOnlyList<AgentRunDto> Runs { get; private set; } = [];
    public string? ErrorMessage { get; private set; }

    /// <summary>Runs the current filters match, across every page.</summary>
    public int TotalCount { get; private set; }

    public int PageCount => Math.Max(1, (TotalCount + PageSize - 1) / PageSize);
    public bool HasOlder => PageIndex < PageCount;
    public bool HasNewer => PageIndex > 1;

    public bool IsSignedIn => User.Identity?.IsAuthenticated == true;
    public bool IsAdministrator => User.IsInRole("administrator");
    public bool HasFilters => !string.IsNullOrWhiteSpace(Status) || From is not null || To is not null;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn) return Page();

        // Read the page explicitly: a BindProperty named "page" collides with Page(), and Razor
        // swallows a query key called "page" as its own route value, so the key is pageNumber.
        // A junk or missing value means the first page.
        if (int.TryParse(Request.Query["pageNumber"], out var page) && page > 1) PageIndex = page;

        try
        {
            await LoadRunsAsync(cancellationToken);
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

    public async Task<IActionResult> OnPostAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn) return Challenge();

        if (string.IsNullOrWhiteSpace(Goal))
        {
            ErrorMessage = "Describe what the agent should do.";
            return await ReloadAsync(cancellationToken);
        }

        try
        {
            var run = await api.StartRunAsync(Goal.Trim(), cancellationToken);
            return RedirectToPage("/Run", new { id = run.Id });
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            return await ReloadAsync(cancellationToken);
        }
    }

    private async Task LoadRunsAsync(CancellationToken cancellationToken)
    {
        PageIndex = Math.Max(PageIndex, 1);
        // The count comes from the same filters, so page links and "page X of Y" agree.
        TotalCount = await api.CountRunsAsync(Status, From, To, cancellationToken);
        // Long arithmetic, clamped to the API's own skip bound, so an absurd pageNumber cannot
        // overflow into a negative offset that silently shows page one.
        var skip = (int)Math.Clamp((long)(PageIndex - 1) * PageSize, 0, 100_000);
        Runs = await api.ListRunsAsync(Status, From, To, PageSize, skip, cancellationToken);
    }

    private async Task<IActionResult> ReloadAsync(CancellationToken cancellationToken)
    {
        try { await LoadRunsAsync(cancellationToken); }
        catch (ApiException) { }
        catch (SessionExpiredException) { }
        return Page();
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
