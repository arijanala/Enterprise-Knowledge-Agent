using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize(Roles = "administrator")]
public sealed class ModelSettingsModel(ApiClient api) : PageModel
{
    public ModelSettingsDto? Settings { get; private set; }
    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Settings = await api.GetModelSettingsAsync(cancellationToken);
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

    public async Task<IActionResult> OnPostSelectAsync(string model, CancellationToken cancellationToken)
    {
        try
        {
            await api.SelectModelAsync(model, cancellationToken);
            TempData["Message"] = "The selected model is now effective for new runs.";
            return RedirectToPage("/ModelSettings");
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            Settings = await api.GetModelSettingsAsync(cancellationToken);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken cancellationToken)
    {
        try
        {
            var result = await api.TestModelConnectionAsync(cancellationToken);
            TempData["Message"] = $"Connection test completed: {result.Status}.";
            return RedirectToPage("/ModelSettings");
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            Settings = await api.GetModelSettingsAsync(cancellationToken);
            return Page();
        }
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
