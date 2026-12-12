using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize(Roles = "administrator")]
public sealed class ApprovalsModel(ApiClient api) : PageModel
{
    public IReadOnlyList<ApprovalContextDto> Pending { get; private set; } = [];
    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Pending = await api.ListPendingApprovalContextsAsync(cancellationToken);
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

    public async Task<IActionResult> OnPostDecideAsync(
        Guid runId, Guid approvalId, string decision, string? comment, CancellationToken cancellationToken)
    {
        try
        {
            await api.DecideAsync(runId, approvalId, decision, comment, cancellationToken);
            return RedirectToPage("/Run", new { id = runId });
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            Pending = await api.ListPendingApprovalContextsAsync(cancellationToken);
            return Page();
        }
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
