using KnowledgeAgent.Ui.Models;
using KnowledgeAgent.Ui.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

[Authorize(Roles = "administrator")]
public sealed class PlaybookEditModel(ApiClient api) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public Guid? Id { get; set; }

    [BindProperty]
    public string Name { get; set; } = "";

    [BindProperty]
    public string Service { get; set; } = "payments-api";

    [BindProperty]
    public string GoalTemplate { get; set; } =
        "Investigate the {service} incident, gather evidence, and respond safely with human approval before any privileged action.";

    [BindProperty]
    public string[] AllowedTools { get; set; } = [];

    [BindProperty]
    public string[] RequiredEvidenceSources { get; set; } = [];

    [BindProperty]
    public string VerificationStepsText { get; set; } = "";

    public PlaybookDto? Playbook { get; private set; }
    public IReadOnlyList<PlaybookToolDto> Tools { get; private set; } = [];
    public PlaybookValidationDto? Validation { get; private set; }
    public PlaybookDryRunDto? Preview { get; private set; }
    public string? ErrorMessage { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken cancellationToken)
    {
        try
        {
            Tools = await api.ListPlaybookToolsAsync(cancellationToken);
            if (Id is { } id)
            {
                Playbook = await api.GetPlaybookAsync(id, cancellationToken);
                if (Playbook is null) return NotFound();
                Fill(Playbook);
            }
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

    public async Task<IActionResult> OnPostSaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            // POST does not run OnGet, so load the tool catalog before deriving approval expectations.
            Tools = await api.ListPlaybookToolsAsync(cancellationToken);
            var payload = BuildPayload();
            if (Id is { } id)
            {
                await api.UpdatePlaybookAsync(id, payload, cancellationToken);
                TempData["Message"] = "Draft saved.";
                return RedirectToPage("/PlaybookEdit", new { id });
            }
            var created = await api.CreatePlaybookAsync(payload, cancellationToken);
            TempData["Message"] = "Draft created.";
            return RedirectToPage("/PlaybookEdit", new { id = created.Id });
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

    public async Task<IActionResult> OnPostValidateAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } id) return RedirectToPage("/PlaybookEdit");
        try
        {
            Validation = await api.ValidatePlaybookAsync(id, cancellationToken);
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
        return await ReloadAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostDryRunAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } id) return RedirectToPage("/PlaybookEdit");
        try
        {
            Preview = await api.DryRunPlaybookAsync(id, cancellationToken);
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
        return await ReloadAsync(cancellationToken);
    }

    public async Task<IActionResult> OnPostPublishAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } id) return RedirectToPage("/PlaybookEdit");
        try
        {
            await api.PublishPlaybookAsync(id, cancellationToken);
            TempData["Message"] = "Playbook published. This version is now immutable.";
            return RedirectToPage("/PlaybookEdit", new { id });
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            ErrorMessage = ex.Message;
            try { Validation = await api.ValidatePlaybookAsync(id, cancellationToken); }
            catch (ApiException) { }
            return await ReloadAsync(cancellationToken);
        }
    }

    public async Task<IActionResult> OnPostNewVersionAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } id) return RedirectToPage("/PlaybookEdit");
        try
        {
            var draft = await api.NewPlaybookVersionAsync(id, cancellationToken);
            TempData["Message"] = $"New draft version v{draft.Version} created.";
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
            return RedirectToPage("/PlaybookEdit", new { id });
        }
    }

    public async Task<IActionResult> OnPostRetireAsync(CancellationToken cancellationToken)
    {
        if (Id is not { } id) return RedirectToPage("/Playbooks");
        try
        {
            await api.RetirePlaybookAsync(id, cancellationToken);
            TempData["Message"] = "Playbook retired. It can no longer be started.";
            return RedirectToPage("/Playbooks");
        }
        catch (SessionExpiredException)
        {
            await SignOutAsync();
            return RedirectToPage("/SignIn");
        }
        catch (ApiException ex)
        {
            TempData["Error"] = ex.Message;
            return RedirectToPage("/PlaybookEdit", new { id });
        }
    }

    private PlaybookRequestPayload BuildPayload()
    {
        var allowedTools = AllowedTools ?? [];
        var requiredEvidence = RequiredEvidenceSources ?? [];
        var selected = allowedTools
            .Where(tool => !string.IsNullOrWhiteSpace(tool))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var privileged = Tools.Where(tool => tool.RequiresApproval &&
                selected.Contains(tool.Name, StringComparer.OrdinalIgnoreCase))
            .Select(tool => new PlaybookApprovalExpectationDto(tool.Name, "require_approval"))
            .ToArray();
        var verification = new List<PlaybookVerificationStepDto>();
        foreach (var line in (VerificationStepsText ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var split = line.IndexOf(':');
            if (split <= 0) continue;
            verification.Add(new PlaybookVerificationStepDto(
                line[..split].Trim(), line[(split + 1)..].Trim()));
        }
        return new PlaybookRequestPayload(
            Name?.Trim() ?? "",
            Service?.Trim() ?? "",
            GoalTemplate?.Trim() ?? "",
            selected,
            requiredEvidence.Where(source => !string.IsNullOrWhiteSpace(source))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            privileged,
            verification.ToArray());
    }

    private void Fill(PlaybookDto playbook)
    {
        Name = playbook.Name;
        Service = playbook.Service;
        GoalTemplate = playbook.GoalTemplate;
        AllowedTools = playbook.AllowedTools.ToArray();
        RequiredEvidenceSources = playbook.RequiredEvidenceSources.ToArray();
        VerificationStepsText = string.Join('\n',
            playbook.VerificationSteps.Select(step => $"{step.Tool}: {step.Evidence}"));
    }

    private async Task<IActionResult> ReloadAsync(CancellationToken cancellationToken)
    {
        try
        {
            Tools = await api.ListPlaybookToolsAsync(cancellationToken);
            if (Id is { } id)
            {
                Playbook = await api.GetPlaybookAsync(id, cancellationToken);
                if (Playbook is null) return NotFound();
                var keepName = Name;
                var keepService = Service;
                var keepGoal = GoalTemplate;
                var keepAllowed = AllowedTools;
                var keepEvidence = RequiredEvidenceSources;
                var keepVerification = VerificationStepsText;
                Fill(Playbook);
                if (!string.IsNullOrWhiteSpace(keepName)) Name = keepName;
                if (!string.IsNullOrWhiteSpace(keepService)) Service = keepService;
                if (!string.IsNullOrWhiteSpace(keepGoal)) GoalTemplate = keepGoal;
                if (keepAllowed.Length > 0) AllowedTools = keepAllowed;
                if (keepEvidence.Length > 0) RequiredEvidenceSources = keepEvidence;
                if (!string.IsNullOrWhiteSpace(keepVerification)) VerificationStepsText = keepVerification;
            }
        }
        catch (ApiException ex)
        {
            ErrorMessage ??= ex.Message;
        }
        return Page();
    }

    private Task SignOutAsync() =>
        HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
}
