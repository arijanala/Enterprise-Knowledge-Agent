using KnowledgeAgent.Application.Agent;
using Microsoft.Extensions.DependencyInjection;

namespace KnowledgeAgent.SecurityTests;

/// <summary>
/// A missing registration would only surface when the first run starts, which is the worst time to
/// find it. Resolving the loop from the real service provider catches it at test time.
/// </summary>
public sealed class AgentWiringTests
{
    [Fact]
    public void AgentLoopAndToolsResolveFromTheApiContainer()
    {
        using var factory = new TestWebApplicationFactory();
        using var scope = factory.Services.CreateScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAgentRunner>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAgentRunStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IServiceHealthStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IIncidentTicketStore>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAgentModel>());

        var registry = scope.ServiceProvider.GetRequiredService<IToolRegistry>();
        var tools = registry.List();

        Assert.Equal(6, tools.Count);
        Assert.Contains(tools, tool => tool.Name == "search_runbooks" && !tool.RequiresApproval);
        Assert.Contains(tools, tool => tool.Name == "get_incident_context" && !tool.RequiresApproval);
        Assert.Contains(tools, tool => tool.Name == "restart_service" && tool.RequiresApproval);
        Assert.Contains(tools, tool => tool.Name == "create_incident_ticket" && tool.RequiresApproval);
        Assert.All(tools, tool => Assert.False(string.IsNullOrWhiteSpace(tool.Description)));
    }
}
