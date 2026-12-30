using System.Globalization;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// A privileged, reversible action with a narrow scope: set the replica count for one deployment.
/// The runner stores the exact arguments and waits for a person before this executes. After an
/// ambiguous result, reconciliation only reads the deployment; it never sends the scale again.
/// </summary>
public sealed class ScaleDeploymentTool(
    IDeploymentScaler scaler, IDeploymentReader? deployments = null, TimeProvider? clock = null) : IAgentTool, IActionReconciler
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
        if (result.Succeeded) return ToolResult.Ok(result.Message);
        return result.OutcomeUnknown ? ToolResult.Unknown(result.Message) : ToolResult.Fail(result.Message);
    }

    public async Task<ActionReconciliationEvidence> ReconcileAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow();
        var service = ToolArguments.Get(arguments, "service");
        var raw = ToolArguments.Get(arguments, "replicas");
        if (service is null || raw is null ||
            !int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var requested))
        {
            return new ActionReconciliationEvidence(false, null,
                "The stored arguments could not be read for reconciliation; the outcome remains unknown.",
                "Kubernetes deployment read", now);
        }

        if (deployments is null || !deployments.Enabled)
        {
            return new ActionReconciliationEvidence(false, null,
                $"The read-only deployment lookup is not available to reconcile deployment '{service}'.",
                "Kubernetes deployment read", now);
        }

        var listed = await deployments.ListRecentAsync(context.TenantId, service, ct);
        var deployment = listed?.FirstOrDefault(item =>
            string.Equals(item.Name, service.Trim(), StringComparison.OrdinalIgnoreCase));
        if (deployment is null)
        {
            return new ActionReconciliationEvidence(false, null,
                $"The read-only lookup did not return deployment '{service}'; the target state could not be determined.",
                "Kubernetes deployment read", now);
        }

        var requestedObserved = deployment.DesiredReplicas == requested;
        var summary =
            $"Deployment '{deployment.Name}' reports desired={deployment.DesiredReplicas} and ready={deployment.ReadyReplicas} " +
            $"after the ambiguous result. Requested desired count {requested} is {(requestedObserved ? "currently observed" : "not currently observed")}; " +
            "ready state is distinct from desired state.";
        return new ActionReconciliationEvidence(
            StateObserved: true,
            RequestedStateObserved: requestedObserved,
            Summary: summary,
            Source: "Kubernetes deployment read (read-only)",
            ObservedAt: now,
            DesiredReplicas: deployment.DesiredReplicas,
            ReadyReplicas: deployment.ReadyReplicas);
    }
}
