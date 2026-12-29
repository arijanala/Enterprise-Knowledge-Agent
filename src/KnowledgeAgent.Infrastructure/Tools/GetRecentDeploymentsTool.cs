using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// Read-only operational context: recent deployments, replica readiness, image and last update.
/// Data comes from the configured Kubernetes adapter; nothing here changes a cluster.
/// </summary>
public sealed class GetRecentDeploymentsTool(IDeploymentReader deployments) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        "get_recent_deployments",
        "Read recent Kubernetes deployments for one service, including replica readiness, image and last update.",
        [new ToolParameter("service", "string", "Service name such as payments-api.", Required: false)],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        if (!deployments.Enabled)
            return ToolResult.Fail("The Kubernetes integration is not enabled; no deployment data is available.");

        var service = ToolArguments.Get(arguments, "service");
        var listed = await deployments.ListRecentAsync(context.TenantId, service, ct);
        if (listed is null)
            return ToolResult.Fail("The Kubernetes API is unavailable; no deployment data was read.");
        if (listed.Count == 0)
            return ToolResult.Ok(service is null
                ? "No deployments were found in the configured namespace."
                : $"No deployment matched '{service}' in the configured namespace.");

        var builder = new StringBuilder();
        foreach (var deployment in listed)
        {
            builder.AppendLine(
                $"{deployment.Name}: {deployment.Status} ({deployment.ReadyReplicas}/{deployment.DesiredReplicas} ready), " +
                $"image {deployment.Image}" +
                (deployment.UpdatedAt is null ? "" : $", updated {deployment.UpdatedAt:u}"));
        }
        return ToolResult.Ok(builder.ToString().Trim());
    }
}
