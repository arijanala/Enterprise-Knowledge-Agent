using System.Security.Cryptography;
using System.Text;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// The security-relevant part of a tool's policy: its name, whether it needs human approval, and
/// whether the environment allow-list still admits it. Approvals store this fingerprint so a
/// decision made before a deployment cannot execute under a different policy afterwards.
/// </summary>
public static class ToolPolicy
{
    public static bool IsAllowed(AgentOptions options, string name) =>
        options.AllowedTools.Length == 0 ||
        options.AllowedTools.Contains(name, StringComparer.OrdinalIgnoreCase);

    public static string Fingerprint(ToolDescriptor descriptor, AgentOptions options)
    {
        var allowList = options.AllowedTools.Length == 0
            ? "*"
            : string.Join(",", options.AllowedTools.Select(tool => tool.ToLowerInvariant())
                .Order(StringComparer.Ordinal));
        var canonical = $"{descriptor.Name.ToLowerInvariant()}|requiresApproval={descriptor.RequiresApproval}|allow={allowList}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }
}
