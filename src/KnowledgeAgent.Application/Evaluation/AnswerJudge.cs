using System.Text.Json;
using KnowledgeAgent.Application.Prompts;

namespace KnowledgeAgent.Application.Evaluation;

/// <summary>Rubric scores for one grounded answer. Both dimensions are in [0, 1].</summary>
public sealed record AnswerJudgement(double Faithfulness, double Relevancy, string Rationale);

public interface IAnswerJudge
{
    Task<AnswerJudgement> JudgeAsync(
        string question, string answer, string context, CancellationToken ct);
}

/// <summary>
/// LLM-as-judge for grounded answers. The judge sees only the question, the answer and the retrieved
/// context; its prompt is versioned like every other prompt, and a malformed verdict is an error
/// rather than a silently fabricated score.
/// </summary>
public sealed class LlmAnswerJudge(ILlmClient llm, IPromptRegistry prompts) : IAnswerJudge
{
    public async Task<AnswerJudgement> JudgeAsync(
        string question, string answer, string context, CancellationToken ct)
    {
        var prompt = prompts.AnswerJudge.Text
            .Replace("{question}", question, StringComparison.Ordinal)
            .Replace("{answer}", answer, StringComparison.Ordinal)
            .Replace("{context}", context, StringComparison.Ordinal);

        var response = await llm.GenerateAsync(new LlmRequest(prompt), ct);
        return Parse(response.Answer);
    }

    public static AnswerJudgement Parse(string text)
    {
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start)
            throw new InvalidOperationException("The judge did not return a JSON verdict.");

        try
        {
            using var document = JsonDocument.Parse(text[start..(end + 1)]);
            var root = document.RootElement;
            if (!root.TryGetProperty("faithfulness", out var faithfulness) ||
                !root.TryGetProperty("relevancy", out var relevancy) ||
                faithfulness.ValueKind != JsonValueKind.Number ||
                relevancy.ValueKind != JsonValueKind.Number)
                throw new InvalidOperationException("The judge verdict is missing a score.");

            var rationale = root.TryGetProperty("rationale", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
            return new AnswerJudgement(
                Math.Clamp(faithfulness.GetDouble(), 0, 1),
                Math.Clamp(relevancy.GetDouble(), 0, 1),
                rationale);
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("The judge verdict was not valid JSON.", ex);
        }
    }
}
