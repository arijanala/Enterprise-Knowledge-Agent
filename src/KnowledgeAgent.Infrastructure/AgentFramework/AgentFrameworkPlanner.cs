using KnowledgeAgent.Application.Agent;
using Microsoft.Agents.AI;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Infrastructure.AgentFramework;

/// <summary>
/// Microsoft Agent Framework implementation of the planning boundary. The framework runs the
/// agent (instructions, turn management, response aggregation) and this class adapts the result
/// back to the text protocol the loop already parses.
///
/// Tools are intentionally not registered with the framework: its automatic function invocation
/// would execute a tool before the runner's approval gate, allow-list and argument validation have
/// seen it. The framework plans; the runner acts.
/// </summary>
public sealed class AgentFrameworkPlanner(
    IAgentModel textModel,
    ILogger<AgentFrameworkPlanner> logger) : IAgentModel
{
    public const string AgentName = "KnowledgeAgentPlanner";

    public async Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
    {
        var chatClient = new AgentModelChatClient(textModel);
        AIAgent agent = new ChatClientAgent(
            chatClient,
            instructions: request.SystemPrompt,
            name: AgentName,
            description: "Plans one tool call or one answer per turn for a governed operations agent.");

        var response = await agent.RunAsync(request.UserPrompt, cancellationToken: ct);
        var text = response.Text;
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("The agent framework planner returned no text.");

        logger.LogDebug("Agent framework planner produced {CharCount} characters", text.Length);
        return new AgentModelResponse(text, chatClient.LastModelId ?? AgentName);
    }
}
