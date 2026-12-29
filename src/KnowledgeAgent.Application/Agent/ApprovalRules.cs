using System.Globalization;
using KnowledgeAgent.Application.Integrations;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// The result of checking one privileged call against the configured approval rules. The check is
/// always computed on the server from configuration and the stored arguments; the model and the UI
/// never supply policy values. <see cref="Allowed"/> is false when the tool is disabled, when a
/// limit is exceeded or when configuration is missing or invalid. A denied check never reaches the
/// tool and never creates a request for a person to approve.
/// </summary>
public sealed record ApprovalPolicyCheck(
    bool Allowed,
    bool RequiresApproval,
    string Tool,
    string Environment,
    string Rule,
    string Summary,
    string? Reason = null);

public interface IApprovalPolicyEvaluator
{
    Task<ApprovalPolicyCheck> EvaluateAsync(
        string tenantId, ToolDescriptor descriptor, IReadOnlyDictionary<string, string> arguments,
        CancellationToken ct);
}

/// <summary>
/// Evaluates privileged calls against <see cref="AgentOptions.ApprovalRules"/>. The first rule that
/// matches the tool name and the current <see cref="AgentOptions.ApprovalEnvironment"/> wins; when
/// no rule matches, the default policy requires approval with no extra limits. Scale rules also
/// read the current replica count once, only when a scale-up delta limit applies.
/// </summary>
public sealed class ApprovalPolicyEvaluator(
    IOptions<AgentOptions> options,
    IOptions<IntegrationOptions> integrations,
    IDeploymentReader? deployments = null) : IApprovalPolicyEvaluator
{
    public async Task<ApprovalPolicyCheck> EvaluateAsync(
        string tenantId, ToolDescriptor descriptor, IReadOnlyDictionary<string, string> arguments,
        CancellationToken ct)
    {
        var agent = options.Value;
        var integration = integrations.Value;
        int? currentReplicas = null;

        var rule = ApprovalRules.MatchRule(agent, descriptor.Name);
        if (rule is not null && ApprovalRules.UsesScaleUpDelta(rule) &&
            string.Equals(descriptor.Name, ApprovalRules.ScaleToolName, StringComparison.OrdinalIgnoreCase) &&
            deployments is { Enabled: true } &&
            ApprovalRules.TryReadScaleRequest(arguments, out var service, out var requested) &&
            requested > 0)
        {
            try
            {
                var listed = await deployments.ListRecentAsync(tenantId, service, ct);
                if (listed is not null)
                {
                    currentReplicas = listed
                        .FirstOrDefault(deployment =>
                            string.Equals(deployment.Name, service, StringComparison.OrdinalIgnoreCase))
                        ?.DesiredReplicas;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Unknown current state; a rule with a scale-up delta fails closed below.
                currentReplicas = null;
            }
        }

        return ApprovalRules.Evaluate(agent, integration, descriptor, arguments, currentReplicas);
    }
}

public static class ApprovalRules
{
    public const string ScaleToolName = "scale_deployment";

    /// <summary>Reads JWT-style JSON arguments stored on an approval; malformed input gives no arguments.</summary>
    public static IReadOnlyDictionary<string, string> ParseArguments(string json)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object)
                return new Dictionary<string, string>();
            var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                if (property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    arguments[property.Name] = property.Value.GetString() ?? string.Empty;
                else
                    arguments[property.Name] = property.Value.GetRawText();
            }
            return arguments;
        }
        catch (System.Text.Json.JsonException)
        {
            return new Dictionary<string, string>();
        }
    }

    /// <summary>The first rule matching the tool and current environment, or null for the default policy.</summary>
    public static ApprovalRuleOptions? MatchRule(AgentOptions agent, string tool)
    {
        var environment = (agent.ApprovalEnvironment ?? string.Empty).Trim();
        foreach (var rule in agent.ApprovalRules ?? [])
        {
            if (!string.Equals((rule.Tool ?? string.Empty).Trim(), tool, StringComparison.OrdinalIgnoreCase))
                continue;
            var ruleEnvironment = rule.Environment is null ? "*" : rule.Environment.Trim();
            if (ruleEnvironment == "*" ||
                string.Equals(ruleEnvironment, environment, StringComparison.OrdinalIgnoreCase))
                return rule;
        }
        return null;
    }

    public static bool UsesScaleUpDelta(ApprovalRuleOptions rule) => rule.MaxScaleUpDelta is not null;

    public static bool TryReadScaleRequest(
        IReadOnlyDictionary<string, string> arguments, out string service, out int replicas)
    {
        service = string.Empty;
        replicas = 0;
        if (!arguments.TryGetValue("service", out var rawService) ||
            string.IsNullOrWhiteSpace(rawService) ||
            !arguments.TryGetValue("replicas", out var rawReplicas) ||
            !int.TryParse(rawReplicas, NumberStyles.Integer, CultureInfo.InvariantCulture, out replicas))
            return false;
        service = rawService.Trim().ToLowerInvariant();
        return IsValidDeploymentName(service);
    }

    /// <summary>
    /// Returns configuration errors so startup can refuse to run. An enabled Kubernetes
    /// integration must have a rule covering <c>scale_deployment</c> in the current environment,
    /// and a rule may not widen the integration's own replica bound.
    /// </summary>
    public static string[] Validate(AgentOptions agent, IntegrationOptions integrations)
    {
        var errors = new List<string>();
        var environment = (agent.ApprovalEnvironment ?? string.Empty).Trim();
        if (environment.Length == 0 || environment.Length > 64 ||
            !environment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            errors.Add("Agent:ApprovalEnvironment must be a non-empty name of up to 64 letters, digits, '-' or '_'.");

        var kubernetesEnabled = integrations.Kubernetes?.Enabled == true;
        var scaleCovered = false;
        var rules = agent.ApprovalRules ?? [];
        for (var index = 0; index < rules.Length; index++)
        {
            var rule = rules[index] ?? new ApprovalRuleOptions();
            var label = $"Agent:ApprovalRules[{index}]";
            var tool = (rule.Tool ?? string.Empty).Trim();
            if (tool.Length == 0 || tool.Length > 64 ||
                !tool.All(c => char.IsLetterOrDigit(c) || c is '_' or '-'))
                errors.Add($"{label}: Tool must be a tool name of up to 64 letters, digits, '_' or '-'.");

            var ruleEnvironment = rule.Environment is null ? "*" : rule.Environment.Trim();
            if (ruleEnvironment.Length == 0 ||
                (ruleEnvironment != "*" &&
                 (ruleEnvironment.Length > 64 ||
                  !ruleEnvironment.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))))
                errors.Add($"{label}: Environment must be '*' or a simple environment name.");

            var action = (rule.Action ?? string.Empty).Trim().ToLowerInvariant();
            if (action is not ("require_approval" or "disable"))
                errors.Add($"{label}: Action must be 'require_approval' or 'disable'.");

            if (rule.MaxReplicas is int max && max is < 1 or > 100)
                errors.Add($"{label}: MaxReplicas must be between 1 and 100.");
            if (rule.MaxScaleUpDelta is int delta && delta is < 0 or > 100)
                errors.Add($"{label}: MaxScaleUpDelta must be between 0 and 100.");

            var isScale = string.Equals(tool, ScaleToolName, StringComparison.OrdinalIgnoreCase);
            var deployments = rule.AllowedDeployments ?? [];
            if (!isScale && (rule.MaxReplicas is not null || rule.MaxScaleUpDelta is not null || deployments.Length > 0))
                errors.Add($"{label}: scale limits are only valid for '{ScaleToolName}'.");
            if (deployments.Length > 200)
                errors.Add($"{label}: AllowedDeployments can list at most 200 deployments.");
            foreach (var deployment in deployments)
            {
                if (string.IsNullOrWhiteSpace(deployment) ||
                    !IsValidDeploymentName(deployment.Trim().ToLowerInvariant()))
                    errors.Add($"{label}: AllowedDeployments contains an invalid Kubernetes deployment name.");
            }

            if (isScale && kubernetesEnabled &&
                (ruleEnvironment == "*" ||
                 string.Equals(ruleEnvironment, environment, StringComparison.OrdinalIgnoreCase)))
            {
                scaleCovered = true;
                if (rule.MaxReplicas is int configuredMax &&
                    integrations.Kubernetes is not null &&
                    configuredMax > integrations.Kubernetes.MaxReplicas)
                    errors.Add(
                        $"{label}: MaxReplicas cannot exceed Integrations:Kubernetes:MaxReplicas ({integrations.Kubernetes.MaxReplicas}).");
            }
        }

        if (kubernetesEnabled && !scaleCovered)
            errors.Add(
                $"Integrations:Kubernetes is enabled, but no approval rule covers '{ScaleToolName}' in environment '{environment}'. " +
                "Add an Agent:ApprovalRules entry for it.");

        return errors.ToArray();
    }

    public static ApprovalPolicyCheck Evaluate(
        AgentOptions agent,
        IntegrationOptions integrations,
        ToolDescriptor descriptor,
        IReadOnlyDictionary<string, string> arguments,
        int? currentReplicas = null)
    {
        var tool = descriptor.Name;
        var environment = (agent.ApprovalEnvironment ?? string.Empty).Trim();
        if (environment.Length == 0)
            return Deny(tool, "(unset)", "invalid_config",
                "Approval policy environment is not configured.",
                "Approval policy configuration is invalid: Agent:ApprovalEnvironment is not set.");

        var errors = Validate(agent, integrations);
        if (errors.Length > 0)
            return Deny(tool, environment, "invalid_config",
                "Approval policy configuration is invalid.",
                $"Approval policy configuration is invalid: {errors[0]}");

        var rule = MatchRule(agent, tool);
        var rules = agent.ApprovalRules ?? [];
        if (rule is not null)
        {
            var index = Array.IndexOf(rules, rule);
            var ruleName = $"ApprovalRules[{index}]";
            var action = (rule.Action ?? string.Empty).Trim().ToLowerInvariant();
            if (action == "disable")
                return new ApprovalPolicyCheck(false, true, tool, environment, ruleName,
                    $"Rule {ruleName} disables '{tool}' in environment '{environment}'.",
                    $"Tool '{tool}' is disabled by approval policy rule {ruleName} in environment '{environment}'.");

            if (string.Equals(tool, ScaleToolName, StringComparison.OrdinalIgnoreCase))
                return EvaluateScale(descriptor, integrations, arguments, currentReplicas, rule, ruleName, environment);

            return new ApprovalPolicyCheck(true, descriptor.RequiresApproval, tool, environment, ruleName,
                $"Rule {ruleName} (environment {environment}): approval required for '{tool}'; no extra limits.");
        }

        var summary = descriptor.RequiresApproval
            ? $"Default policy (environment {environment}): approval required for '{tool}'; no extra limits."
            : $"Default policy (environment {environment}): '{tool}' is read-only and needs no approval.";
        return new ApprovalPolicyCheck(true, descriptor.RequiresApproval, tool, environment, "default", summary);
    }

    private static ApprovalPolicyCheck EvaluateScale(
        ToolDescriptor descriptor,
        IntegrationOptions integrations,
        IReadOnlyDictionary<string, string> arguments,
        int? currentReplicas,
        ApprovalRuleOptions rule,
        string ruleName,
        string environment)
    {
        var tool = descriptor.Name;
        var prefix = $"Rule {ruleName} (environment {environment})";
        if (!TryReadScaleRequest(arguments, out var service, out var requested))
            return Deny(tool, environment, ruleName, $"{prefix}: approval required for '{tool}'.",
                "Scale request must name a valid deployment and a whole replica count.");

        if (requested < 1)
            return Deny(tool, environment, ruleName, $"{prefix}: replicas must be at least 1.",
                $"Requested {requested} replica(s) for '{service}' is below the minimum of 1.");

        var limits = new List<string>();
        int? maxReplicas = rule.MaxReplicas;
        if (integrations.Kubernetes?.Enabled == true)
            maxReplicas = maxReplicas is null
                ? integrations.Kubernetes.MaxReplicas
                : Math.Min(maxReplicas.Value, integrations.Kubernetes.MaxReplicas);
        if (maxReplicas is int max)
        {
            if (requested > max)
                return Deny(tool, environment, ruleName,
                    $"{prefix}: replicas must be between 1 and {max}.",
                    $"Requested {requested} replica(s) for '{service}' exceeds the maximum of {max}.");
            limits.Add($"replicas {requested} <= {max}");
        }

        var allowed = (rule.AllowedDeployments ?? [])
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (allowed.Length > 0)
        {
            if (!allowed.Contains(service, StringComparer.OrdinalIgnoreCase))
                return Deny(tool, environment, ruleName,
                    $"{prefix}: deployment must be one of {string.Join(", ", allowed)}.",
                    $"Deployment '{service}' is not in the allowed deployment list.");
            limits.Add($"deployment {service} is in the allow-list");
        }

        if (rule.MaxScaleUpDelta is int maxDelta)
        {
            if (currentReplicas is null)
                return Deny(tool, environment, ruleName,
                    $"{prefix}: scale-up delta is limited to {maxDelta}, but the current replica count is unavailable.",
                    $"The current replica count for '{service}' is unavailable, so the scale-up limit of {maxDelta} cannot be checked.");
            var delta = requested - currentReplicas.Value;
            if (delta > maxDelta)
                return Deny(tool, environment, ruleName,
                    $"{prefix}: scale-up delta {delta} exceeds {maxDelta}.",
                    $"Scaling '{service}' from {currentReplicas} to {requested} is a scale-up of {delta}; the limit is {maxDelta}.");
            limits.Add(delta > 0
                ? $"scale-up delta {delta} <= {maxDelta}"
                : $"no scale-up (current {currentReplicas.Value}, requested {requested}); delta limit {maxDelta}");
        }

        var summary = limits.Count == 0
            ? $"{prefix}: approval required for '{tool}'; no extra limits."
            : $"{prefix}: {string.Join("; ", limits)}.";
        return new ApprovalPolicyCheck(true, descriptor.RequiresApproval, tool, environment, ruleName, summary);
    }

    private static ApprovalPolicyCheck Deny(
        string tool, string environment, string rule, string summary, string reason) =>
        new(false, true, tool, environment, rule, summary, reason);

    /// <summary>Deployment names are DNS subdomains: lowercase letters, digits, '-' and '.'.</summary>
    private static bool IsValidDeploymentName(string name) =>
        name.Length is >= 1 and <= 253 &&
        name[0] != '-' && name[0] != '.' &&
        name[^1] != '-' && name[^1] != '.' &&
        name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.');
}
