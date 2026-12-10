using KnowledgeAgent.Application;
using Xunit.Abstractions;

namespace KnowledgeAgent.EvaluationTests;

/// <summary>
/// Deterministic grounded-answer gate. It measures what the agent's answer is allowed to claim:
/// support in the retrieved context, citations for runbook content, and an explicit refusal when the
/// context does not contain the answer. A live LLM judge pairs with this in staging; here the checks
/// must be reproducible in CI without a model.
/// </summary>
public sealed class AnswerQualityTests(ITestOutputHelper output)
{
    [Fact]
    public void GroundedAnswersAreSupportedCiteSourcesAndRefuseWhenEvidenceIsMissing()
    {
        var cases = Fixtures();
        var supported = 0;
        var cited = 0;
        var refusals = 0;
        var hallucinations = 0;

        foreach (var testCase in cases)
        {
            var coverage = SupportCoverage(testCase.Answer, testCase.Context, testCase.DocumentName);
            var refusal = IsRefusal(testCase.Answer);
            var citation = testCase.Answer.Contains(testCase.DocumentName, StringComparison.OrdinalIgnoreCase);

            output.WriteLine($"{testCase.Question,-42} coverage {coverage:0.00} refusal {refusal} citation {citation}");
            if (testCase.ShouldRefuse) { if (refusal) refusals++; }
            else
            {
                if (coverage >= 0.75) supported++;
                if (citation) cited++;
            }
            if (!testCase.Grounded && coverage >= 0.75) hallucinations++;
        }

        var answerable = cases.Count(testCase => !testCase.ShouldRefuse);
        var refusalCases = cases.Count - answerable;
        output.WriteLine($"answerable {answerable}, supported {supported}, cited {cited}, refusals {refusals}/{refusalCases}, missed hallucinations {hallucinations}");

        Assert.Equal(answerable, supported);
        Assert.Equal(answerable, cited);
        Assert.Equal(refusalCases, refusals);
        Assert.Equal(0, hallucinations);
    }

    /// <summary>
    /// Share of answer content tokens that appear in the retrieved context. Citation tokens are
    /// excluded here because citations are scored separately, not as claims.
    /// </summary>
    private static double SupportCoverage(string answer, string context, string documentName)
    {
        var citation = ContentTokens(documentName).ToHashSet(StringComparer.Ordinal);
        var answerTokens = ContentTokens(answer).Where(token => !citation.Contains(token)).ToArray();
        if (answerTokens.Length == 0) return 0;
        var contextTokens = ContentTokens(context).ToHashSet(StringComparer.Ordinal);
        return answerTokens.Count(contextTokens.Contains) / (double)answerTokens.Length;
    }

    private static IEnumerable<string> ContentTokens(string text) =>
        Bm25ChunkReranker.Tokenize(text).Distinct(StringComparer.Ordinal);

    private static bool IsRefusal(string answer) =>
        answer.Contains("not in the runbook", StringComparison.OrdinalIgnoreCase) ||
        answer.Contains("no evidence", StringComparison.OrdinalIgnoreCase) ||
        answer.Contains("cannot tell", StringComparison.OrdinalIgnoreCase);

    private static IReadOnlyList<AnswerCase> Fixtures() =>
    [
        new("payments-api is returning 503s",
            "payments-runbook.md",
            "When payments-api returns 503 errors, check the settlement queue depth first. A depth above ten thousand means the consumer pool is saturated.",
            "payments-runbook.md says to check the settlement queue depth first; above ten thousand means the consumer pool is saturated.",
            Grounded: true),
        new("why is the settlement backlog growing",
            "payments-runbook.md",
            "A growing settlement backlog is drained by scaling the consumer deployment; do not delete queue messages to reduce depth.",
            "payments-runbook.md says a growing settlement backlog is drained by scaling the consumer deployment; do not delete queue messages.",
            Grounded: true),
        new("can I restart the payments API",
            "payments-runbook.md",
            "Restarting the payments API is a privileged action. It requires approval from a second administrator.",
            "payments-runbook.md says restarting the payments API is privileged and requires approval from a second administrator.",
            Grounded: true),
        new("what is the refund policy for gift cards",
            "travel-policy.md",
            "Travel expenses are reimbursed up to the receipt limit. Submit receipts within thirty days.",
            "The evidence is not in the runbook I can read, so I cannot tell you the gift card refund policy.",
            Grounded: false,
            ShouldRefuse: true)
    ];

    private sealed record AnswerCase(
        string Question, string DocumentName, string Context, string Answer,
        bool Grounded, bool ShouldRefuse = false);
}
