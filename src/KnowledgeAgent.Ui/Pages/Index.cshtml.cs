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

    /// <summary>Whether an older page exists, so the list does not need a count query.</summary>
    public bool HasOlder { get; private set; }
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
        // One row beyond the page tells us whether an older page exists.
        var page = await api.ListRunsAsync(Status, From, To, PageSize + 1, (PageIndex - 1) * PageSize,
            cancellationToken);
        HasOlder = page.Count > PageSize;
        Runs = page.Take(PageSize).ToArray();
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
