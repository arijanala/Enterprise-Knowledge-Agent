using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize]
public sealed class ServicesModel(ApiClient api) : PageModel
{
    public IReadOnlyList<ServiceHealthDto> Services { get; private set; } = [];
    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Services = await api.ListServicesAsync(cancellationToken);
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

    /// <summary>Known statuses get a colour; anything a future probe reports stays neutral.</summary>
    public static string BadgeClass(string status) => status.ToLowerInvariant() switch
    {
        "healthy" or "ok" or "up" => "badge-ok",
        "degraded" or "warn" or "warning" or "slow" or "partial" => "badge-warn",
        "down" or "outage" or "unavailable" or "failed" => "badge-danger",
        _ => ""
    };

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
