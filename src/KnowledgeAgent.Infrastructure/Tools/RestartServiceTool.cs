using KnowledgeAgent.Application.Agent;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// A privileged action. The reference build only records the request; it never touches
/// infrastructure. The point of the tool is the approval gate in front of it.
/// </summary>
public sealed class RestartServiceTool(IServiceHealthStore services, TimeProvider clock) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        "restart_service",
        "Restart a service (simulated in this reference build). Requires a recorded human approval before it runs.",
        [
            new ToolParameter("service", "string", "Service name to restart."),
            new ToolParameter("reason", "string", "Why the restart is needed.", Required: false)
        ],
        RequiresApproval: true,
        Impact: "Restarts the service. In-flight requests are dropped and clients may see errors "
              + "until the service is healthy again.",
        Reversible: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var service = ToolArguments.Get(arguments, "service");
        if (service is null) return ToolResult.Fail("The 'service' argument is required.");

        var health = await services.GetAsync(context.TenantId, service, ct);
        if (health is null) return ToolResult.Fail($"Unknown service '{service}'.");

        var now = clock.GetUtcNow();
        await services.RecordRestartAsync(context.TenantId, service, now, ct);

        return ToolResult.Ok(
            $"Restart of '{service}' recorded at {now:u}. Simulation only: no infrastructure was touched.");
    }
}
