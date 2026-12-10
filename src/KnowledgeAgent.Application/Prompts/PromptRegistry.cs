using System.Security.Cryptography;
using System.Text;
using KnowledgeAgent.Application.Agent;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Application.Prompts;

public sealed class PromptOptions
{
    public const string SectionName = "Prompts";

    /// <summary>Optional override of the planning system prompt. Empty uses the built-in text.</summary>
    public string? AgentSystem { get; set; }

    /// <summary>Optional override of the read-only specialist system prompt.</summary>
    public string? SubAgent { get; set; }

    /// <summary>Optional override of the answer-quality judge prompt.</summary>
    public string? AnswerJudge { get; set; }
}

/// <summary>
/// A prompt and the hash of its exact text. The hash is the version: editing one word produces a new
/// version, so a trajectory or evaluation run can always be tied to the instructions that produced it.
/// </summary>
public sealed record PromptTemplate(string Name, string Text, string Version);

public interface IPromptRegistry
{
    PromptTemplate AgentSystem { get; }
    PromptTemplate SubAgent { get; }
    PromptTemplate AnswerJudge { get; }
}

public sealed class PromptRegistry(IOptions<PromptOptions> options) : IPromptRegistry
{
    /// <summary>Built-in prompts with no configuration; used by tests and direct construction.</summary>
    public static PromptRegistry Default { get; } = new(Options.Create(new PromptOptions()));

    public PromptTemplate AgentSystem { get; } =
        Build("agent-system", options.Value.AgentSystem, AgentPromptBuilder.SystemPrompt);

    public PromptTemplate SubAgent { get; } =
        Build("sub-agent", options.Value.SubAgent, AgentPromptBuilder.SubAgentPrompt);

    public PromptTemplate AnswerJudge { get; } =
        Build("answer-judge", options.Value.AnswerJudge, AgentPromptBuilder.AnswerJudgePrompt);

    private static PromptTemplate Build(string name, string? overrideText, string fallback)
    {
        var text = string.IsNullOrWhiteSpace(overrideText) ? fallback : overrideText.Trim();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        return new PromptTemplate(name, text, hash[..12]);
    }
}
