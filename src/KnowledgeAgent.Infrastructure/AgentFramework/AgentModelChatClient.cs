using KnowledgeAgent.Application.Agent;
using Microsoft.Extensions.AI;

namespace KnowledgeAgent.Infrastructure.AgentFramework;

/// <summary>
/// Exposes the text-only planning model as an <see cref="IChatClient"/> so Microsoft Agent
/// Framework can drive it. The adapter is deliberately thin: the framework owns instructions,
/// conversation shape and retries, while the provider stays a single text completion.
/// </summary>
public sealed class AgentModelChatClient(IAgentModel model) : IChatClient
{
    /// <summary>The provider's model identifier for the most recent response, if it reported one.</summary>
    public string? LastModelId { get; private set; }

    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var history = messages as IReadOnlyList<ChatMessage> ?? messages.ToList();
        // ChatClientAgent may pass instructions as a chat option rather than a system message,
        // so both carriers are folded back into the system prompt the text model expects.
        var system = string.Join("\n\n", history
            .Where(message => message.Role == ChatRole.System)
            .Select(message => message.Text)
            .Prepend(options?.Instructions)
            .Where(text => !string.IsNullOrWhiteSpace(text)));
        var user = string.Join("\n\n", history
            .Where(message => message.Role != ChatRole.System)
            .Select(message => message.Text)
            .Where(text => !string.IsNullOrWhiteSpace(text)));

        var response = await model.CompleteAsync(new AgentModelRequest(system, user), cancellationToken);
        LastModelId = response.Model;
        return new ChatResponse(new ChatMessage(ChatRole.Assistant, response.Text))
        {
            ModelId = response.Model
        };
    }

    /// <summary>
    /// The planner consumes one complete decision per turn, so streaming is not part of the
    /// contract. Streaming the timeline is a run-level concern, not a model concern.
    /// </summary>
    public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("The planning model is not streamed; agent runs are.");

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(IAgentModel) ? model : null;

    public void Dispose()
    {
        // The inner model is owned by the container.
    }
}
