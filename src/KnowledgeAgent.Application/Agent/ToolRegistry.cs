namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// The set of tools a run may call. Duplicate names are a configuration error, not a last-one-wins
/// race, because two tools with one name would make an approval ambiguous.
/// </summary>
public sealed class ToolRegistry : IToolRegistry
{
    private readonly Dictionary<string, IAgentTool> _tools;

    public ToolRegistry(IEnumerable<IAgentTool> tools)
    {
        _tools = new Dictionary<string, IAgentTool>(StringComparer.OrdinalIgnoreCase);
        foreach (var tool in tools)
        {
            var name = tool.Descriptor.Name?.Trim();
            if (string.IsNullOrWhiteSpace(name))
                throw new InvalidOperationException("An agent tool has no name.");
            if (!_tools.TryAdd(name, tool))
                throw new InvalidOperationException($"Duplicate agent tool '{name}'.");
        }
    }

    public IReadOnlyList<ToolDescriptor> List() =>
        _tools.Values.Select(tool => tool.Descriptor).ToArray();

    public IAgentTool? Find(string name) =>
        string.IsNullOrWhiteSpace(name) ? null : _tools.GetValueOrDefault(name.Trim());
}
