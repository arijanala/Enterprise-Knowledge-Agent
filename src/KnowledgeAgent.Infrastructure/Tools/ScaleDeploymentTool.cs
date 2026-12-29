using System.Globalization;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// A privileged, reversible action with a narrow scope: set the replica count for one deployment.
/// The runner stores the exact arguments and waits for a person before this executes.
/// </summary>
public sealed class ScaleDeploymentTool(IDeploymentScaler scaler) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        "scale_deployment",
        "Set the replica count for one Kubernetes deployment within the configured bound. " +
        "Requires a recorded human approval before it runs.",
        [
            new ToolParameter("service", "string", "Deployment name such as payments-api."),
            new ToolParameter("replicas", "string", "Desired replica count as a whole number.")
        ],
        RequiresApproval: true,
        Impact: "Changes the number of running replicas for one deployment. Scaling back to the " +
                "previous count undoes it.",
        Reversible: true);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var service = ToolArguments.Get(arguments, "service");
        if (service is null) return ToolResult.Fail("The 'service' argument is required.");

        var raw = ToolArguments.Get(arguments, "replicas");
        if (raw is null) return ToolResult.Fail("The 'replicas' argument is required.");
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var replicas))
            return ToolResult.Fail("The 'replicas' argument must be a whole number.");

        if (!scaler.Enabled)
            return ToolResult.Fail("The Kubernetes integration is not enabled.");

        var result = await scaler.ScaleAsync(context.TenantId, service, replicas, ct);
        return result.Succeeded ? ToolResult.Ok(result.Message) : ToolResult.Fail(result.Message);
    }
}
