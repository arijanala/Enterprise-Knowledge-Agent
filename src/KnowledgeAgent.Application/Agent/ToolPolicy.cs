using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// The security-relevant part of a tool's policy: its name, whether it needs human approval, the
/// environment allow-list, and the approval rules that apply to its tool and environment. Approvals
/// store this fingerprint so a decision made before a deployment or policy change cannot execute
/// under a different policy afterwards.
/// </summary>
public static class ToolPolicy
{
    public static bool IsAllowed(AgentOptions options, string name) =>
        options.AllowedTools.Length == 0 ||
        options.AllowedTools.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static string Fingerprint(
        ToolDescriptor descriptor, AgentOptions options, IntegrationOptions? integrations = null)
    {
        var allowList = options.AllowedTools.Length == 0
            ? "*"
            : string.Join(",", options.AllowedTools.Select(tool => tool.ToLowerInvariant())
                .Order(StringComparer.Ordinal));
        var environment = (options.ApprovalEnvironment ?? string.Empty).Trim().ToLowerInvariant();
        var rules = (options.ApprovalRules ?? [])
            .Where(rule =>
                string.Equals((rule.Tool ?? string.Empty).Trim(), descriptor.Name, StringComparison.OrdinalIgnoreCase) &&
                (rule.Environment is null ||
                 string.Equals(rule.Environment.Trim(), "*", StringComparison.Ordinal) ||
                 string.Equals(rule.Environment.Trim(), environment, StringComparison.OrdinalIgnoreCase)))
            .Select(rule => new
            {
                environment = rule.Environment?.Trim().ToLowerInvariant(),
                action = (rule.Action ?? "").Trim().ToLowerInvariant(),
                maxReplicas = rule.MaxReplicas,
                maxScaleUpDelta = rule.MaxScaleUpDelta,
                allowedDeployments = (rule.AllowedDeployments ?? [])
                    .Select(name => name.Trim().ToLowerInvariant())
                    .Order(StringComparer.Ordinal)
                    .ToArray()
            })
            .ToArray();
        var kubernetesMax = integrations?.Kubernetes?.Enabled == true
            ? integrations.Kubernetes.MaxReplicas
            : (int?)null;
        var canonical = JsonSerializer.Serialize(new
        {
            name = descriptor.Name.ToLowerInvariant(),
            requiresApproval = descriptor.RequiresApproval,
            allow = allowList,
            approvalEnvironment = environment,
            rules,
            kubernetesMaxReplicas = kubernetesMax
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
