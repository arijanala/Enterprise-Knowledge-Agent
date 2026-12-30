using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize]
public sealed class RunModel(ApiClient api) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid Id { get; set; }

    public AgentRunDetailDto? Detail { get; private set; }
    public string? ErrorMessage { get; private set; }
    public IReadOnlyList<string> MyGroups { get; private set; } = [];
    public bool IsAdministrator => User.IsInRole("administrator");

    public IReadOnlyList<ApprovalDto> PendingApprovals =>
        Detail?.Approvals.Where(approval => approval.Decision == "Pending").ToArray() ?? [];

    public IReadOnlyList<string> SharedGroups => Detail?.Run.SharedGroups ?? [];

    public IReadOnlyList<ActionDto> Actions => Detail?.Actions ?? [];

    public IReadOnlyList<ActionDto> UnknownActions =>
        Actions.Where(action => string.Equals(action.State, "OutcomeUnknown", StringComparison.Ordinal)).ToArray();

    public bool HasUnknownOutcome => UnknownActions.Count > 0;

    /// <summary>True when a privileged action ran before the run ended or failed.</summary>
    public bool HasExecutedAction =>
        Detail?.Steps.Any(step => string.Equals(step.Kind, "ActionOutcome", StringComparison.Ordinal)) == true;

    public static string ActionStateLabel(string state) => state switch
    {
        "ApprovedNotStarted" => "Approved, not started",
        "DispatchStarted" => "Dispatch started",
        "ConfirmedSuccess" => "Confirmed success",
        "KnownFailure" => "Known failure",
        "OutcomeUnknown" => "Outcome unknown",
        _ => state
    };

    /// <summary>Runs record the owner's token subject, so the owner check is exact.</summary>
    public bool IsOwner => Detail is not null &&
        string.Equals(User.FindFirst("sub")?.Value, Detail.Run.CreatedBy, StringComparison.Ordinal);

    public bool CanCancel =>
        (IsOwner || IsAdministrator) &&
        (Detail?.Run.Status is "Running" or "WaitingForApproval" or "Queued");

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        MyGroups = ClaimGroups.Read(User);
        try
        {
            Detail = await api.GetRunAsync(Id, cancellationToken);
            if (Detail is null) return NotFound();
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

    /// <summary>
    /// Proxies the API event stream to the browser. The bearer token stays server-side; the page
    /// itself is authorized, and the API re-checks ownership on the stream.
    /// </summary>
    public async Task<IActionResult> OnGetEventsAsync(int after, CancellationToken cancellationToken)
    {
        HttpResponseMessage upstream;
        try
        {
            upstream = await api.OpenRunEventsAsync(Id, Math.Max(0, after), cancellationToken);
        }
        catch (SessionExpiredException)
        {
            return Challenge();
        }
        catch (ApiException)
        {
            return StatusCode(502);
        }

        using (upstream)
        {
            if (!upstream.IsSuccessStatusCode) return StatusCode((int)upstream.StatusCode);

            Response.ContentType = "text/event-stream";
            Response.Headers.CacheControl = "no-cache";
            await using var body = await upstream.Content.ReadAsStreamAsync(cancellationToken);
            await body.CopyToAsync(Response.Body, cancellationToken);
        }

        return new EmptyResult();
    }

    public async Task<IActionResult> OnPostCancelAsync(CancellationToken cancellationToken)
    {
        try
        {
            await api.CancelRunAsync(Id, cancellationToken);
            return RedirectToPage("/Run", new { id = Id });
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

        Detail = await api.GetRunAsync(Id, cancellationToken);
        return Detail is null ? NotFound() : Page();
    }

    public async Task<IActionResult> OnPostShareAsync(
        string[]? groups, CancellationToken cancellationToken)
    {
        try
        {
            await api.ShareRunAsync(Id, groups ?? [], cancellationToken);
            TempData["Message"] = groups is { Length: > 0 }
                ? "The run is shared with the selected teams."
                : "The run is private again.";
            return RedirectToPage("/Run", new { id = Id });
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

        MyGroups = ClaimGroups.Read(User);
        try { Detail = await api.GetRunAsync(Id, cancellationToken); }
        catch (ApiException) { }
        return Detail is null ? NotFound() : Page();
    }

    public async Task<IActionResult> OnPostDecideAsync(
        Guid approvalId, string decision, string? comment, CancellationToken cancellationToken)
    {
        try
        {
            await api.DecideAsync(Id, approvalId, decision, comment, cancellationToken);
            return RedirectToPage("/Run", new { id = Id });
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

        Detail = await api.GetRunAsync(Id, cancellationToken);
        if (Detail is null) return NotFound();
        return Page();
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
