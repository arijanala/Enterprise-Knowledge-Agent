using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize]
public sealed class PlaybooksModel(ApiClient api) : PageModel
{
    public IReadOnlyList<PlaybookDto> Published { get; private set; } = [];
    public IReadOnlyList<PlaybookDto> All { get; private set; } = [];
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Published = await api.ListPublishedPlaybooksAsync(cancellationToken);
            if (IsAdministrator) All = await api.ListPlaybooksAsync(cancellationToken);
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

    public async Task<IActionResult> OnPostStartAsync(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var run = await api.StartPlaybookRunAsync(id, cancellationToken);
            return RedirectToPage("/Run", new { id = run.Id });
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage("/Playbooks");
        }
    }

    public async Task<IActionResult> OnPostStarterAsync(CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();
        try
        {
            var draft = await api.CreateStarterPlaybookAsync(cancellationToken);
            TempData["Message"] = $"Starter playbook draft v{draft.Version} created. Review and publish it.";
            return RedirectToPage("/PlaybookEdit", new { id = draft.Id });
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage("/Playbooks");
        }
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
