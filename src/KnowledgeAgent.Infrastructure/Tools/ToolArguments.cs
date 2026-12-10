namespace KnowledgeAgent.Infrastructure.Tools;

internal static class ToolArguments
{
    /// <summary>
    /// Case-insensitive lookup. The parser returns a case-insensitive dictionary, but approvals and
    /// tests can hand tools an ordinary one, so never rely on the comparer.
    /// </summary>
    public static string? Get(IReadOnlyDictionary<string, string> arguments, string name)
    {
        foreach (var pair in arguments)
        {
            if (!pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            var value = pair.Value?.Trim();
            return string.IsNullOrEmpty(value) ? null : value;
        }
        return null;
    }
}
