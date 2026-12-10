using KnowledgeAgent.Application.Agent;

namespace KnowledgeAgent.UnitTests;

internal sealed class ScriptedAgentModel(params string[] responses) : IAgentModel
{
    private readonly Queue<string> _responses = new(responses);

    public List<AgentModelRequest> Requests { get; } = [];

    public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        if (_responses.Count == 0)
            throw new InvalidOperationException("The scripted model ran out of responses.");
        return Task.FromResult(new AgentModelResponse(_responses.Dequeue(), "scripted-model"));
    }
}

internal sealed class ThrowingAgentModel : IAgentModel
{
    public Task<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken ct) =>
        throw new InvalidOperationException("provider unavailable");
}

internal sealed class StubTool : IAgentTool
{
    private readonly Func<IReadOnlyDictionary<string, string>, ToolResult> _invoke;

    public StubTool(
        string name,
        bool requiresApproval = false,
        Func<IReadOnlyDictionary<string, string>, ToolResult>? invoke = null,
        params ToolParameter[] parameters)
    {
        _invoke = invoke ?? (_ => ToolResult.Ok($"{name} observation"));
        Descriptor = new ToolDescriptor(name, $"{name} description", parameters, requiresApproval);
    }

    public ToolDescriptor Descriptor { get; }

    public int Calls { get; private set; }
    public IReadOnlyDictionary<string, string>? LastArguments { get; private set; }
    public ToolInvocationContext? LastContext { get; private set; }

    public Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        Calls++;
        LastArguments = arguments;
        LastContext = context;
        return Task.FromResult(_invoke(arguments));
    }
}

internal sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
