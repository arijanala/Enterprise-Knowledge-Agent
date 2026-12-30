using System.Text.Json;
using System.Text.RegularExpressions;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application;

public sealed record PlaybookValidationResult(
    bool Valid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Checks,
    PlaybookSnapshot? Snapshot);

public sealed record PlaybookDryRunPreview(
    bool SafeToPublish,
    bool WritesExecuted,
    string ResolvedGoal,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> ForbiddenTools,
    IReadOnlyList<string> RequiredEvidenceSources,
    IReadOnlyList<string> ApprovalRequiredTools,
    IReadOnlyList<string> VerificationTools,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Checks);

/// <summary>Durable tenant-scoped store for playbooks. Published rows are immutable.</summary>
public interface IPlaybookStore
{
    Task<PlaybookRecord> CreateDraftAsync(PlaybookRecord playbook, CancellationToken ct);
    Task<PlaybookRecord?> UpdateDraftAsync(PlaybookRecord playbook, CancellationToken ct);
    Task<PlaybookRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct);
    Task<IReadOnlyList<PlaybookRecord>> ListAsync(string tenantId, bool publishedOnly, CancellationToken ct);
    Task<bool> TryPublishAsync(Guid id, string tenantId, string publishedBy, DateTimeOffset now,
        string validationSummary, CancellationToken ct);
    Task<bool> TryRetireAsync(Guid id, string tenantId, DateTimeOffset now, CancellationToken ct);
    Task<int> NextVersionAsync(string tenantId, string name, CancellationToken ct);
}

/// <summary>
/// Server-side validation for playbook configuration. It reuses the deployment allow-list and the
/// real tool registry, so a playbook can only narrow global permissions. It never executes a tool.
/// </summary>
public sealed partial class PlaybookValidator(
    IToolRegistry tools,
    IOptions<AgentOptions> agentOptions)
{
    public const int MaxNameChars = 128;
    public const int MaxServiceChars = 128;
    public const int MaxFieldChars = 2000;
    public const int MaxListItems = 16;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex ServicePattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9 ._-]*$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"://|<script|javascript:|\$\{|\{\{|`|\beval\s*\(|\bexec\s*\(|api[_-]?key|password|secret|bearer\s|authorization:", RegexOptions.IgnoreCase)]
    private static partial Regex ForbiddenContent();

    private static readonly string ServicePlaceholder = "{service}";

    public PlaybookValidationResult Validate(PlaybookRecord playbook)
    {
        var errors = new List<string>();
        var checks = new List<string>();

        CheckText(errors, "name", playbook.Name, MaxNameChars, required: true);
        if (!string.IsNullOrWhiteSpace(playbook.Name) && !NamePattern().IsMatch(playbook.Name.Trim()))
            errors.Add("Playbook name must start with a letter or digit and use only letters, digits, spaces, dots, underscores or hyphens.");

        CheckText(errors, "service", playbook.Service, MaxServiceChars, required: true);
        if (!string.IsNullOrWhiteSpace(playbook.Service) && !ServicePattern().IsMatch(playbook.Service.Trim()))
            errors.Add("Service must be a lowercase name with letters, digits or hyphens (for example payments-api).");

        CheckText(errors, "goal template", playbook.GoalTemplate, MaxFieldChars, required: true);
        CheckBraceTemplate(errors, playbook.GoalTemplate);
        CheckLength(errors, "goal template", playbook.GoalTemplate, agentOptions.Value.MaxGoalChars);
        if (!string.IsNullOrWhiteSpace(playbook.GoalTemplate) &&
            playbook.GoalTemplate.Replace("{service}", playbook.Service ?? string.Empty, StringComparison.Ordinal).Trim().Length < AgentRunner.MinGoalLength)
            errors.Add($"Goal template must resolve to at least {AgentRunner.MinGoalLength} characters.");

        var allowed = new List<string>();
        if (playbook.AllowedTools is null || playbook.AllowedTools.Length == 0)
            errors.Add("At least one allowed tool is required.");
        else if (playbook.AllowedTools.Length > MaxListItems)
            errors.Add($"A playbook may select at most {MaxListItems} tools.");
        else
        {
            foreach (var raw in playbook.AllowedTools)
            {
                var name = raw?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add("Allowed tool names must not be empty.");
                    continue;
                }
                if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
                    allowed.Add(name);
            }
            foreach (var name in allowed)
            {
                var tool = tools.Find(name);
                if (tool is null)
                {
                    errors.Add($"Tool '{name}' is not registered.");
                    continue;
                }
                if (!ToolPolicy.IsAllowed(agentOptions.Value, tool.Descriptor.Name))
                    errors.Add($"Tool '{name}' is disabled by the deployment allow-list; a playbook cannot add it.");
            }
        }

        if (allowed.Count > 0)
            checks.Add($"Allowed tools are a subset of the deployment allow-list: {string.Join(", ", allowed)}.");

        // Evidence sources must be read-only tools the playbook actually allows.
        var evidence = new List<string>();
        if (playbook.RequiredEvidenceSources is null || playbook.RequiredEvidenceSources.Length == 0)
            errors.Add("At least one required evidence source is required.");
        else if (playbook.RequiredEvidenceSources.Length > MaxListItems)
            errors.Add($"A playbook may require at most {MaxListItems} evidence sources.");
        else
        {
            foreach (var raw in playbook.RequiredEvidenceSources)
            {
                var name = raw?.Trim() ?? string.Empty;
                if (string.IsNullOrWhiteSpace(name))
                {
                    errors.Add("Evidence source names must not be empty.");
                    continue;
                }
                if (!evidence.Contains(name, StringComparer.OrdinalIgnoreCase)) evidence.Add(name);
            }
            foreach (var name in evidence)
            {
                var tool = tools.Find(name);
                if (tool is null)
                {
                    errors.Add($"Evidence source '{name}' is not a known tool.");
                    continue;
                }
                if (tool.Descriptor.RequiresApproval)
                    errors.Add($"Evidence source '{name}' must be read-only; it requires approval.");
                if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"Evidence source '{name}' must also be in the playbook's allowed tools.");
            }
        }

        // Approval expectations: every privileged allowed tool must keep a human approval.
        var expectations = playbook.ApprovalExpectations ?? [];
        if (expectations.Length > MaxListItems)
            errors.Add($"A playbook may define at most {MaxListItems} approval expectations.");
        var seenExpectations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var expectation in expectations)
        {
            var name = expectation?.Tool?.Trim() ?? string.Empty;
            var mode = expectation?.Mode?.Trim().ToLowerInvariant() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add("Approval expectations must name a tool.");
                continue;
            }
            if (!seenExpectations.Add(name))
            {
                errors.Add($"Approval expectation for '{name}' is duplicated.");
                continue;
            }
            var tool = tools.Find(name);
            if (tool is null)
            {
                errors.Add($"Approval expectation names unknown tool '{name}'.");
                continue;
            }
            if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
                errors.Add($"Approval expectation for '{name}' must name an allowed tool.");
            if (mode is not ("require_approval" or "none"))
            {
                errors.Add($"Approval expectation for '{name}' must be 'require_approval' or 'none'.");
                continue;
            }
            if (tool.Descriptor.RequiresApproval && mode == "none")
                errors.Add($"Tool '{name}' is privileged; a playbook cannot remove its approval requirement.");
        }
        foreach (var name in allowed)
        {
            var tool = tools.Find(name);
            if (tool?.Descriptor.RequiresApproval == true &&
                !expectations.Any(expectation =>
                    string.Equals(expectation?.Tool?.Trim(), name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(expectation?.Mode?.Trim(), "require_approval", StringComparison.OrdinalIgnoreCase)))
            {
                errors.Add($"Privileged tool '{name}' must have an explicit require_approval expectation.");
            }
        }
        if (allowed.Count > 0 && errors.All(error => !error.Contains("approval", StringComparison.OrdinalIgnoreCase)))
            checks.Add("Privileged tools keep server-side human approval; playbook approval rules only narrow the global policy.");

        // Post-action verification: read-only tools that are allowed and cannot be omitted when a write is possible.
        var verification = new List<PlaybookVerificationStep>();
        var steps = playbook.VerificationSteps ?? [];
        if (steps.Length > MaxListItems)
            errors.Add($"A playbook may define at most {MaxListItems} verification steps.");
        foreach (var step in steps)
        {
            var name = step?.Tool?.Trim() ?? string.Empty;
            var evidenceText = step?.Evidence?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(name))
            {
                errors.Add("Each verification step must name a tool.");
                continue;
            }
            if (string.IsNullOrWhiteSpace(evidenceText))
                errors.Add($"Verification step '{name}' needs a short evidence description.");
            CheckText(errors, $"verification step '{name}' evidence", evidenceText, 256, required: false);
            var tool = tools.Find(name);
            if (tool is null)
            {
                errors.Add($"Verification step names unknown tool '{name}'.");
                continue;
            }
            if (tool.Descriptor.RequiresApproval)
                errors.Add($"Verification step '{name}' must be read-only; it requires approval.");
            if (!allowed.Contains(name, StringComparer.OrdinalIgnoreCase))
                errors.Add($"Verification step '{name}' must be in the playbook's allowed tools.");
            if (verification.All(existing => !string.Equals(existing.Tool, name, StringComparison.OrdinalIgnoreCase)))
                verification.Add(new PlaybookVerificationStep(name, evidenceText));
        }
        var privileged = allowed
            .Where(name => tools.Find(name)?.Descriptor.RequiresApproval == true)
            .ToArray();
        if (privileged.Length > 0 && verification.Count == 0)
            errors.Add("A playbook that allows a privileged action needs at least one read-only post-action verification step.");
        if (verification.Count > 0)
            checks.Add($"Post-action verification uses read-only tools: {string.Join(", ", verification.Select(step => step.Tool))}.");

        var valid = errors.Count == 0;
        return new PlaybookValidationResult(
            valid,
            errors,
            checks,
            valid
                ? new PlaybookSnapshot(playbook.Id, (playbook.Name ?? string.Empty).Trim(), playbook.Version,
                    (playbook.Service ?? string.Empty).Trim(), (playbook.GoalTemplate ?? string.Empty).Trim(),
                    allowed.ToArray(), evidence.ToArray(),
                    expectations.Select(e => new PlaybookApprovalExpectation(
                        (e?.Tool ?? string.Empty).Trim(), (e?.Mode ?? string.Empty).Trim().ToLowerInvariant())).ToArray(),
                    verification.ToArray())
                : null);
    }

    /// <summary>A read-only preview. It validates configuration and never invokes a tool.</summary>
    public PlaybookDryRunPreview Preview(PlaybookRecord playbook)
    {
        var result = Validate(playbook);
        var allowed = playbook.AllowedTools?.Select(tool => tool?.Trim() ?? string.Empty)
            .Where(tool => tool.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray() ?? [];
        var allowedSet = allowed.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var allTools = tools.List().Select(tool => tool.Name).ToArray();
        var forbidden = allTools.Where(name => !allowedSet.Contains(name)).ToArray();
        var approvalRequired = allTools
            .Where(name => tools.Find(name)?.Descriptor.RequiresApproval == true)
            .Where(name => allowedSet.Contains(name))
            .ToArray();
        return new PlaybookDryRunPreview(
            result.Valid,
            WritesExecuted: false,
            ResolveGoal(playbook),
            allowed,
            forbidden,
            playbook.RequiredEvidenceSources ?? [],
            approvalRequired,
            playbook.VerificationSteps?.Select(step => step.Tool).Where(tool => !string.IsNullOrWhiteSpace(tool)).ToArray() ?? [],
            result.Errors,
            result.Checks);
    }

    public static string ResolveGoal(PlaybookRecord playbook) =>
        (playbook.GoalTemplate ?? string.Empty).Replace("{service}", playbook.Service ?? string.Empty, StringComparison.Ordinal);

    private static void CheckText(List<string> errors, string field, string? value, int maxChars, bool required)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            if (required) errors.Add($"A {field} is required.");
            return;
        }
        if (value.Length > maxChars)
            errors.Add($"The {field} must be {maxChars} characters or fewer.");
        if (ForbiddenContent().IsMatch(value))
            errors.Add($"The {field} must not contain URLs, scripts, expressions, credentials or provider configuration.");
    }

    private static void CheckBraceTemplate(List<string> errors, string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return;
        var stripped = template.Replace(ServicePlaceholder, string.Empty, StringComparison.Ordinal);
        if (stripped.Contains('{') || stripped.Contains('}'))
            errors.Add("The goal template may only use the {service} placeholder; other braces are not allowed.");
    }

    private static void CheckLength(List<string> errors, string field, string? value, int maxChars)
    {
        if (!string.IsNullOrWhiteSpace(value) && value.Length > maxChars)
            errors.Add($"The {field} must be {maxChars} characters or fewer.");
    }
}

/// <summary>
/// Maps a published playbook to a new run. The playbook configuration is snapshotted into the run,
/// and the run's own tool catalog is narrowed to the snapshot's allow-list plus the global policy.
/// </summary>
public sealed class PlaybookService(
    IPlaybookStore store,
    PlaybookValidator validator,
    TimeProvider clock)
{
    public const string StarterName = "payments-api-incident-response";

    public async Task<IReadOnlyList<PlaybookRecord>> ListAsync(string tenantId, bool publishedOnly, CancellationToken ct) =>
        await store.ListAsync(tenantId, publishedOnly, ct);

    public async Task<PlaybookRecord?> GetAsync(Guid id, string tenantId, CancellationToken ct) =>
        await store.GetAsync(id, tenantId, ct);

    public async Task<(PlaybookRecord? Playbook, PlaybookValidationResult? Validation)> CreateDraftAsync(
        string tenantId, string actor, PlaybookRecord draft, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var version = draft.Version > 0
            ? draft.Version
            : await store.NextVersionAsync(tenantId, draft.Name?.Trim() ?? string.Empty, ct);
        var record = draft with
        {
            Id = draft.Id == Guid.Empty ? Guid.NewGuid() : draft.Id,
            TenantId = tenantId,
            Name = draft.Name?.Trim() ?? string.Empty,
            Version = version,
            Service = draft.Service?.Trim() ?? string.Empty,
            GoalTemplate = draft.GoalTemplate?.Trim() ?? string.Empty,
            Status = PlaybookStatus.Draft,
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
            PublishedAt = null,
            PublishedBy = null,
            RetiredAt = null,
            ValidationSummary = null
        };
        var created = await store.CreateDraftAsync(record, ct);
        return (created, null);
    }

    public async Task<PlaybookRecord?> UpdateDraftAsync(
        Guid id, string tenantId, PlaybookRecord draft, CancellationToken ct)
    {
        var existing = await store.GetAsync(id, tenantId, ct);
        if (existing is null) return null;
        if (existing.Status != PlaybookStatus.Draft)
            throw new ConflictException("Published or retired playbook versions are immutable. Create a new draft version instead.");
        var record = existing with
        {
            Name = draft.Name?.Trim() ?? string.Empty,
            Service = draft.Service?.Trim() ?? string.Empty,
            GoalTemplate = draft.GoalTemplate?.Trim() ?? string.Empty,
            AllowedTools = draft.AllowedTools ?? [],
            RequiredEvidenceSources = draft.RequiredEvidenceSources ?? [],
            ApprovalExpectations = draft.ApprovalExpectations ?? [],
            VerificationSteps = draft.VerificationSteps ?? [],
            UpdatedAt = clock.GetUtcNow()
        };
        return await store.UpdateDraftAsync(record, ct);
    }

    public async Task<PlaybookRecord> CreateNewVersionDraftAsync(
        Guid sourceId, string tenantId, string actor, CancellationToken ct)
    {
        var source = await store.GetAsync(sourceId, tenantId, ct)
                     ?? throw new ResourceNotFoundException("The playbook was not found.");
        var now = clock.GetUtcNow();
        var nextVersion = await store.NextVersionAsync(tenantId, source.Name, ct);
        var draft = source with
        {
            Id = Guid.NewGuid(),
            Version = nextVersion,
            Status = PlaybookStatus.Draft,
            CreatedBy = actor,
            CreatedAt = now,
            UpdatedAt = now,
            PublishedAt = null,
            PublishedBy = null,
            RetiredAt = null,
            ValidationSummary = null
        };
        return await store.CreateDraftAsync(draft, ct);
    }

    public async Task<PlaybookValidationResult> ValidateAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var playbook = await store.GetAsync(id, tenantId, ct)
                       ?? throw new ResourceNotFoundException("The playbook was not found.");
        return validator.Validate(playbook);
    }

    public async Task<PlaybookDryRunPreview> PreviewAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var playbook = await store.GetAsync(id, tenantId, ct)
                       ?? throw new ResourceNotFoundException("The playbook was not found.");
        return validator.Preview(playbook);
    }

    public async Task<PlaybookValidationResult> PublishAsync(
        Guid id, string tenantId, string actor, CancellationToken ct)
    {
        var playbook = await store.GetAsync(id, tenantId, ct)
                       ?? throw new ResourceNotFoundException("The playbook was not found.");
        if (playbook.Status != PlaybookStatus.Draft)
            throw new ConflictException("Only a draft playbook can be published.");
        var validation = validator.Validate(playbook);
        if (!validation.Valid) return validation;

        var summary = string.Join(" ", validation.Checks);
        var published = await store.TryPublishAsync(id, tenantId, actor, clock.GetUtcNow(), summary, ct);
        if (!published) throw new ConflictException("The playbook could not be published because it changed state.");
        return validation;
    }

    public async Task<bool> RetireAsync(Guid id, string tenantId, CancellationToken ct) =>
        await store.TryRetireAsync(id, tenantId, clock.GetUtcNow(), ct);

    /// <summary>
    /// Returns the published snapshot for starting a run. The caller passes only the playbook id;
    /// the goal is resolved server-side from the template so a client cannot change the playbook
    /// configuration or inject arbitrary instructions.
    /// </summary>
    public async Task<PlaybookSnapshot?> ResolvePublishedAsync(Guid id, string tenantId, CancellationToken ct)
    {
        var playbook = await store.GetAsync(id, tenantId, ct);
        if (playbook is null || playbook.Status != PlaybookStatus.Published) return null;
        var validation = validator.Validate(playbook);
        if (!validation.Valid || validation.Snapshot is null) return null;
        return PlaybookSnapshot.From(playbook);
    }

    public static string SnapshotJson(PlaybookSnapshot? snapshot) =>
        snapshot is null ? string.Empty : JsonSerializer.Serialize(snapshot, SnapshotJsonOptions);

    public static PlaybookSnapshot? ParseSnapshot(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<PlaybookSnapshot>(json, SnapshotJsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly JsonSerializerOptions SnapshotJsonOptions = new(JsonSerializerDefaults.Web);

    /// <summary>The starter playbook for investigating and safely responding to a payments-api incident.</summary>
    public static PlaybookRecord Starter(string tenantId, string actor, DateTimeOffset now) => new(
        Guid.NewGuid(), tenantId, StarterName, 1, "payments-api",
        "Investigate the {service} incident, gather health and incident context, and safely respond. " +
        "Use only approved tools and wait for human approval before any privileged action.",
        ["search_runbooks", "get_service_health", "get_incident_context", "restart_service"],
        ["get_incident_context"],
        [
            new PlaybookApprovalExpectation("restart_service", "require_approval")
        ],
        [
            new PlaybookVerificationStep("get_service_health", "Read live service health after the action and report the observed status truthfully."),
            new PlaybookVerificationStep("get_incident_context", "Re-read incident context after the action so recovery claims cite current evidence.")
        ],
        PlaybookStatus.Draft, actor, now, now);
}
