using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Infrastructure.AgentFramework;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentFrameworkPlannerTests
{
    [Fact]
    public async Task PlannerRunsThroughAgentFrameworkAndReturnsTheDecisionText()
    {
        var textModel = new ScriptedAgentModel("""{"thought":"done","action":"answer","answer":"All clear."}""");
        var planner = new AgentFrameworkPlanner(textModel, NullLogger<AgentFrameworkPlanner>.Instance);

        var response = await planner.CompleteAsync(
            new AgentModelRequest("SYSTEM RULES", "Goal: check payments-api"), default);

        Assert.Single(textModel.Requests);
        Assert.Contains("SYSTEM RULES", textModel.Requests[0].SystemPrompt);
        Assert.Contains("Goal: check payments-api", textModel.Requests[0].UserPrompt);
        Assert.Equal("""{"thought":"done","action":"answer","answer":"All clear."}""", response.Text);
    }

    [Fact]
    public async Task ChatClientExposesTheUnderlyingTextModel()
    {
        var textModel = new ScriptedAgentModel("answer");
        using var client = new AgentModelChatClient(textModel);

        var response = await client.GetResponseAsync([new(ChatRole.User, "hello")], new() { Instructions = "be brief" });

        Assert.Equal("answer", response.Text);
        Assert.Equal("be brief", textModel.Requests[0].SystemPrompt);
        Assert.Same(textModel, client.GetService(typeof(IAgentModel)));
    }
}
