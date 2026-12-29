using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize]
public sealed class IncidentsModel(ApiClient api) : PageModel
{
    /// <summary>The status filters the API accepts; the open queue is the default view.</summary>
    public static readonly string[] Statuses = ["open", "resolved", "all"];

    [BindProperty(SupportsGet = true)]
    public string? Service { get; set; }

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; } = "open";

    public IncidentListDto? Result { get; private set; }
    public IReadOnlyList<IncidentTicketDto> Tickets => Result?.Tickets ?? [];
    public string? ErrorMessage { get; private set; }
    public bool IsAdministrator => User.IsInRole("administrator");

    public bool IsExternal => string.Equals(Result?.Source, "external", StringComparison.OrdinalIgnoreCase);
    public bool IsUnavailable => string.Equals(Result?.Status, "unavailable", StringComparison.OrdinalIgnoreCase);
    public bool IsUnsupported => string.Equals(Result?.Status, "unsupported", StringComparison.OrdinalIgnoreCase);
    public string SourceLabel => IsExternal ? "External ticketing" : "Local database";
    public string AvailabilityLabel => Result?.Status?.ToLowerInvariant() switch
    {
        "unavailable" => "Unavailable",
        "unsupported" => "Open tickets only",
        _ => "Available"
    };

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        Status = Statuses.Contains(Status) ? Status : "open";

        try
        {
            Result = await api.ListIncidentsAsync(
                string.IsNullOrWhiteSpace(Service) ? null : Service.Trim(), Status, cancellationToken);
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

    public async Task<IActionResult> OnPostResolveAsync(Guid id, CancellationToken cancellationToken)
    {
        if (!IsAdministrator) return Forbid();

        try
        {
            await api.ResolveIncidentAsync(id, cancellationToken);
            TempData["Message"] = "The incident was resolved and left the open queue.";
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
        }

        return RedirectToPage("/Incidents", new { service = Service, status = Status });
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
