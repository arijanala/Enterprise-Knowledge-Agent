using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application;

public enum ModelConnectionStatus { Success, RateLimited, ProviderUnavailable, MalformedResponse, Timeout }

/// <summary>One bounded model connection test result. The message never contains prompts or secrets.</summary>
public sealed record ModelConnectionTestResult(
    string Model,
    string Route,
    ModelConnectionStatus Status,
    string Message,
    DateTimeOffset TestedAt);

/// <summary>Administrator-visible view of the deployment model configuration and latest probe.</summary>
public sealed record ModelSettingsInfo(
    string ActiveModel,
    string DefaultModel,
    string ProviderRoute,
    bool ModelConfigured,
    bool UsingDefaultModel,
    IReadOnlyList<string> AllowedModels,
    ModelConnectionTestResult? LastTest,
    bool CliReachable,
    string? CliDetail);

/// <summary>Durable deployment-level model selection and last connection test.</summary>
public interface IModelSettingsStore
{
    Task<string?> GetSelectedModelAsync(CancellationToken ct);
    Task SetSelectedModelAsync(string model, CancellationToken ct);
    Task<ModelConnectionTestResult?> GetLastTestAsync(CancellationToken ct);
    Task SaveLastTestAsync(ModelConnectionTestResult result, CancellationToken ct);
}

/// <summary>Resolves the deployment allow-list and the active model for new runs.</summary>
public interface IModelSelectionService
{
    string DefaultModel { get; }
    IReadOnlyList<string> AllowedModels { get; }
    bool IsAllowed(string? model);
    string RouteFor(string model);
    string ResolveActiveModel(string? selected);
    Task<string> GetActiveModelAsync(CancellationToken ct);
    Task<string> SelectAsync(string model, CancellationToken ct);
}

public sealed class ModelSelectionService(
    IOptions<OpenCodeOptions> options,
    IModelSettingsStore store) : IModelSelectionService
{
    private OpenCodeOptions Options => options.Value;

    public string DefaultModel => (Options.Model ?? string.Empty).Trim();

    public IReadOnlyList<string> AllowedModels
    {
        get
        {
            if (Options.AllowedModels.Length > 0)
                return Options.AllowedModels.Where(model => !string.IsNullOrWhiteSpace(model))
                    .Select(model => model.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // Backwards-compatible fallback: when no list is configured, only the configured model
            // is selectable, so the UI can never choose an arbitrary model.
            return string.IsNullOrWhiteSpace(DefaultModel) ? [] : [DefaultModel];
        }
    }

    public bool IsAllowed(string? model) =>
        !string.IsNullOrWhiteSpace(model) &&
        AllowedModels.Contains(model.Trim(), StringComparer.OrdinalIgnoreCase);

    public string RouteFor(string model)
    {
        var trimmed = (model ?? string.Empty).Trim();
        var slash = trimmed.IndexOf('/');
        return slash > 0 ? trimmed[..slash] : "opencode";
    }

    public string ResolveActiveModel(string? selected)
    {
        if (IsAllowed(selected)) return MatchAllowed(selected!);
        if (!string.IsNullOrWhiteSpace(DefaultModel) && (AllowedModels.Count == 0 || IsAllowed(DefaultModel)))
            return DefaultModel;
        return AllowedModels.FirstOrDefault() ?? DefaultModel;
    }

    public async Task<string> GetActiveModelAsync(CancellationToken ct) =>
        ResolveActiveModel(await store.GetSelectedModelAsync(ct));

    public async Task<string> SelectAsync(string model, CancellationToken ct)
    {
        if (!IsAllowed(model))
            throw new DocumentValidationException(
                "The selected model is not in the deployment allow-list.");
        var canonical = MatchAllowed(model.Trim());
        await store.SetSelectedModelAsync(canonical, ct);
        return canonical;
    }

    private string MatchAllowed(string model) =>
        AllowedModels.First(candidate => string.Equals(candidate, model, StringComparison.OrdinalIgnoreCase));
}

/// <summary>Runs one bounded, harmless model probe. Faked in normal tests.</summary>
public interface IModelConnectionTester
{
    Task<ModelConnectionTestResult> TestAsync(string model, CancellationToken ct);
}

/// <summary>Reports whether the CLI executable responds. This does not prove provider connectivity.</summary>
public sealed record CliProbeResult(bool Reachable, string Detail);

public interface IModelCliProbe
{
    Task<CliProbeResult> ProbeAsync(CancellationToken ct);
}

/// <summary>Coordinates model settings, selection validation and bounded connection tests.</summary>
public sealed class ModelSettingsService(
    IModelSelectionService selection,
    IModelSettingsStore store,
    IModelConnectionTester tester,
    IModelCliProbe cliProbe,
    TimeProvider clock)
{
    public async Task<ModelSettingsInfo> GetInfoAsync(CancellationToken ct)
    {
        var active = await selection.GetActiveModelAsync(ct);
        var selected = await store.GetSelectedModelAsync(ct);
        var lastTest = await store.GetLastTestAsync(ct);
        var probe = await cliProbe.ProbeAsync(ct);
        return new ModelSettingsInfo(
            active,
            selection.DefaultModel,
            selection.RouteFor(active),
            !string.IsNullOrWhiteSpace(active),
            string.Equals(active, selection.DefaultModel, StringComparison.OrdinalIgnoreCase),
            selection.AllowedModels,
            lastTest,
            probe.Reachable,
            probe.Detail);
    }

    public string RouteFor(string model) => selection.RouteFor(model);

    public Task<string> SelectAsync(string model, CancellationToken ct) =>
        selection.SelectAsync(model, ct);

    public async Task<ModelConnectionTestResult> TestAsync(CancellationToken ct)
    {
        var model = await selection.GetActiveModelAsync(ct);
        ModelConnectionTestResult result;
        if (string.IsNullOrWhiteSpace(model))
        {
            result = new ModelConnectionTestResult(model, "opencode",
                ModelConnectionStatus.ProviderUnavailable,
                "No OpenCode model is configured for this deployment.", clock.GetUtcNow());
        }
        else
        {
            result = await tester.TestAsync(model, ct);
        }

        await store.SaveLastTestAsync(result, ct);
        return result;
    }
}
