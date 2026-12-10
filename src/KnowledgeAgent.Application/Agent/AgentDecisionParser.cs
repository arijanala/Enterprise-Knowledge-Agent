using System.Text.Json;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// Parses the model's single-object action protocol. Models wrap JSON in prose or code fences often
/// enough that the parser scans for the first balanced object instead of trusting the whole reply.
/// </summary>
public static class AgentDecisionParser
{
    public static AgentDecision Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Invalid("The model returned an empty response. Reply with one JSON object.");

        var json = ExtractJsonObject(text);
        if (json is null)
            return Invalid("The model response did not contain a JSON object.");

        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Invalid("The response must be a JSON object.");

            var action = ReadString(root, "action")?.Trim().ToLowerInvariant();
            var thought = ReadString(root, "thought");

            switch (action)
            {
                case "answer":
                    var answer = ReadString(root, "answer")?.Trim();
                    if (string.IsNullOrWhiteSpace(answer))
                        return Invalid("An answer action needs a non-empty 'answer'.");
                    return new AgentDecision(AgentDecisionKind.Answer, thought, Answer: answer);

                case "tool":
                    var tool = ReadString(root, "tool")?.Trim();
                    if (string.IsNullOrWhiteSpace(tool))
                        return Invalid("A tool action needs a 'tool' name.");
                    var arguments = ReadArguments(root);
                    return new AgentDecision(AgentDecisionKind.Tool, thought, tool, arguments);

                case "tools":
                    var calls = ReadCalls(root);
                    if (calls is null)
                        return Invalid("A tools action needs a 'calls' array of up to four {\"tool\",\"arguments\"} objects.");
                    return new AgentDecision(AgentDecisionKind.ParallelTools, thought, Calls: calls);

                case "delegate":
                    var agent = ReadString(root, "agent")?.Trim();
                    var task = ReadString(root, "task")?.Trim();
                    if (string.IsNullOrWhiteSpace(agent))
                        return Invalid("A delegate action needs an 'agent' name.");
                    if (string.IsNullOrWhiteSpace(task) || task.Length < 5)
                        return Invalid("A delegate action needs a 'task' of at least five characters.");
                    return new AgentDecision(AgentDecisionKind.Delegate, thought, Agent: agent, Task: task);

                default:
                    return Invalid("'action' must be \"tool\", \"tools\", \"delegate\" or \"answer\".");
            }
        }
        catch (JsonException)
        {
            return Invalid("The JSON object could not be parsed. Reply with one valid JSON object.");
        }
    }

    private static AgentDecision Invalid(string error) => new(AgentDecisionKind.Invalid, Error: error);

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>At most four parallel calls; more than that is a plan, not a single turn.</summary>
    internal const int MaxParallelCalls = 4;

    private static IReadOnlyList<AgentToolCall>? ReadCalls(JsonElement root)
    {
        if (!root.TryGetProperty("calls", out var array) || array.ValueKind != JsonValueKind.Array)
            return null;

        var calls = new List<AgentToolCall>();
        foreach (var element in array.EnumerateArray())
        {
            if (calls.Count == MaxParallelCalls || element.ValueKind != JsonValueKind.Object) return null;
            var name = ReadString(element, "tool")?.Trim();
            if (string.IsNullOrWhiteSpace(name)) return null;
            calls.Add(new AgentToolCall(name, ReadArguments(element)));
        }
        return calls.Count == 0 ? null : calls;
    }

    /// <summary>Arguments are stringified so tool implementations share one simple signature.</summary>
    private static IReadOnlyDictionary<string, string> ReadArguments(JsonElement root)
    {
        var arguments = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!root.TryGetProperty("arguments", out var value) || value.ValueKind != JsonValueKind.Object)
            return arguments;

        foreach (var property in value.EnumerateObject())
        {
            arguments[property.Name] = property.Value.ValueKind switch
            {
                JsonValueKind.String => property.Value.GetString() ?? string.Empty,
                JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
                _ => property.Value.GetRawText()
            };
        }
        return arguments;
    }

    /// <summary>Returns the first balanced top-level JSON object, ignoring braces inside strings.</summary>
    internal static string? ExtractJsonObject(string text)
    {
        var start = text.IndexOf('{');
        if (start < 0) return null;

        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var index = start; index < text.Length; index++)
        {
            var character = text[index];
            if (inString)
            {
                if (escaped) { escaped = false; continue; }
                if (character == '\\') { escaped = true; continue; }
                if (character == '"') inString = false;
                continue;
            }

            switch (character)
            {
                case '"':
                    inString = true;
                    break;
                case '{':
                    depth++;
                    break;
                case '}':
                    depth--;
                    if (depth == 0) return text[start..(index + 1)];
                    break;
            }
        }
        return null;
    }
}
