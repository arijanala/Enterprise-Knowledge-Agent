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

    public bool IsSignedIn => User.Identity?.IsAuthenticated == true;
    public bool IsAdministrator => User.IsInRole("administrator");
    public bool HasFilters => !string.IsNullOrWhiteSpace(Status) || From is not null || To is not null;

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        if (!IsSignedIn) return Page();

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

    private async Task LoadRunsAsync(CancellationToken cancellationToken) =>
        Runs = await api.ListRunsAsync(Status, From, To, 20, cancellationToken);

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
