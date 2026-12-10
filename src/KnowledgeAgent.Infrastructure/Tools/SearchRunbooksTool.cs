using System.Text;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Runbooks;

namespace KnowledgeAgent.Infrastructure.Tools;

/// <summary>
/// The only way the agent reads the corpus. Authorization happens inside <see cref="IRunbookSearch"/>
/// against the caller's token scope, so a compromised prompt cannot widen what the tool returns.
/// </summary>
public sealed class SearchRunbooksTool(IRunbookSearch search) : IAgentTool
{
    public ToolDescriptor Descriptor { get; } = new(
        "search_runbooks",
        "Search the operations runbooks the caller is authorized to read and return the best matching passages with document names.",
        [new ToolParameter("query", "string", "What to look for, in plain language.")],
        RequiresApproval: false);

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var query = ToolArguments.Get(arguments, "query");
        if (query is null) return ToolResult.Fail("The 'query' argument is required.");

        var result = await search.SearchAsync(query, context.Scope, 4, ct);
        if (result.Passages.Count == 0)
            return ToolResult.Ok("No runbook passage the caller may read matched that query.");

        var builder = new StringBuilder();
        for (var index = 0; index < result.Passages.Count; index++)
        {
            var passage = result.Passages[index];
            var text = passage.Text.Length <= 900
                ? passage.Text
                : string.Concat(passage.Text.AsSpan(0, 900), "…");
            builder.AppendLine($"[{index + 1}] {passage.DocumentName} (chunk {passage.ChunkIndex}): {text}");
            if (builder.Length > 3200) break;
        }

        return ToolResult.Ok(builder.ToString().Trim());
    }
}
