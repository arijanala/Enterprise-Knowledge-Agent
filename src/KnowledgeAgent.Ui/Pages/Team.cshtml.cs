using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

/// <summary>
/// The team workspace: runs teammates shared with one of the signed-in user's teams. It is a
/// read-only view; sharing is decided on the run page by the run's owner.
/// </summary>
[Authorize]
public sealed class TeamModel(ApiClient api) : PageModel
{
    public static readonly string[] Statuses = IndexModel.Statuses;
    public const int PageSize = IndexModel.PageSize;

    public int PageIndex { get; private set; } = 1;

    [BindProperty(SupportsGet = true)]
    public string? Status { get; set; }

    public IReadOnlyList<AgentRunDto> Runs { get; private set; } = [];
    public IReadOnlyList<string> MyGroups { get; private set; } = [];
    public int TotalCount { get; private set; }
    public string? ErrorMessage { get; private set; }

    public int PageCount => Math.Max(1, (TotalCount + PageSize - 1) / PageSize);
    public bool HasOlder => PageIndex < PageCount;
    public bool HasNewer => PageIndex > 1;
    public bool HasStatus => !string.IsNullOrWhiteSpace(Status);

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        MyGroups = ClaimGroups.Read(User);
        if (int.TryParse(Request.Query["pageNumber"], out var page) && page > 1) PageIndex = page;

        if (MyGroups.Count == 0) return Page();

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

    private async Task LoadRunsAsync(CancellationToken cancellationToken)
    {
        PageIndex = Math.Max(PageIndex, 1);
        TotalCount = await api.CountRunsAsync(Status, cancellationToken: cancellationToken, shared: true);
        var skip = (int)Math.Clamp((long)(PageIndex - 1) * PageSize, 0, 100_000);
        Runs = await api.ListRunsAsync(Status, take: PageSize, skip: skip,
            cancellationToken: cancellationToken, shared: true);
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
