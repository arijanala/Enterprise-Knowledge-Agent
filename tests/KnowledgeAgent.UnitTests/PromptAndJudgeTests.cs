using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Evaluation;
using KnowledgeAgent.Application.Prompts;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class PromptAndJudgeTests
{
    [Fact]
    public void AnOverrideChangesTheTextAndTheVersion()
    {
        var defaults = new PromptRegistry(Options.Create(new PromptOptions()));
        var overridden = new PromptRegistry(Options.Create(new PromptOptions
        {
            AgentSystem = "You are a careful demo agent. Reply with one JSON object."
        }));

        Assert.NotEqual(defaults.AgentSystem.Version, overridden.AgentSystem.Version);
        Assert.Contains("careful demo agent", overridden.AgentSystem.Text);
        // Untouched prompts keep their version.
        Assert.Equal(defaults.SubAgent.Version, overridden.SubAgent.Version);
        Assert.Equal(12, overridden.AgentSystem.Version.Length);
    }

    [Fact]
    public async Task TheJudgeParsesARubricVerdict()
    {
        var judge = new LlmAnswerJudge(
            new ScriptedLlmClient("""{"faithfulness":1.2,"relevancy":0.75,"rationale":"supported"}"""),
            new PromptRegistry(Options.Create(new PromptOptions())));

        var verdict = await judge.JudgeAsync("why 503?", "Check the queue.", "The runbook says check the queue.", default);

        Assert.Equal(1d, verdict.Faithfulness);
        Assert.Equal(0.75, verdict.Relevancy);
        Assert.Equal("supported", verdict.Rationale);
    }

    [Fact]
    public async Task TheJudgeSendsQuestionAnswerAndContext()
    {
        var llm = new ScriptedLlmClient("""{"faithfulness":0.5,"relevancy":0.5,"rationale":"partial"}""");
        var judge = new LlmAnswerJudge(llm, new PromptRegistry(Options.Create(new PromptOptions())));

        await judge.JudgeAsync("why 503?", "Check the queue.", "queue depth matters", default);

        Assert.Contains("why 503?", llm.LastPrompt);
        Assert.Contains("Check the queue.", llm.LastPrompt);
        Assert.Contains("queue depth matters", llm.LastPrompt);
    }

    [Fact]
    public void AMalformedVerdictIsAnError()
    {
        Assert.Throws<InvalidOperationException>(() => LlmAnswerJudge.Parse("looks fine to me"));
        Assert.Throws<InvalidOperationException>(() => LlmAnswerJudge.Parse("""{"faithfulness":"high"}"""));
    }

    private sealed class ScriptedLlmClient(string answer) : ILlmClient
    {
        public string LastPrompt { get; private set; } = "";

        public Task<LlmResponse> GenerateAsync(LlmRequest request, CancellationToken ct)
        {
            LastPrompt = request.Prompt;
            return Task.FromResult(new LlmResponse(answer, "scripted-judge"));
        }
    }
}
