using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// The planning model, expressed as one text completion. Keeping the boundary text-only means the
/// loop works with the OpenCode CLI today and with an OpenAI-compatible endpoint later; the JSON
/// protocol lives in the decision parser, not in the provider.
/// </summary>
public sealed class OpenCodeAgentModel(ILlmClient llm) : IAgentModel
{
    public async Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
    {
        var response = await llm.GenerateAsync(
            new LlmRequest($"{request.SystemPrompt}\n\n{request.UserPrompt}"), ct);
        return new AgentModelResponse(response.Answer, response.Model);
    }
}
