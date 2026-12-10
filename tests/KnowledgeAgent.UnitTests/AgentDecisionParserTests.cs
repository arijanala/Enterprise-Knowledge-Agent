using KnowledgeAgent.Application.Agent;

namespace KnowledgeAgent.UnitTests;

public sealed class AgentDecisionParserTests
{
    [Fact]
    public void ParsesAToolDecisionWithArguments()
    {
        var decision = AgentDecisionParser.Parse(
            """{"thought":"need the runbook","action":"tool","tool":"search_runbooks","arguments":{"query":"503"}}""");

        Assert.Equal(AgentDecisionKind.Tool, decision.Kind);
        Assert.Equal("search_runbooks", decision.Tool);
        Assert.Equal("503", decision.Arguments!["query"]);
        Assert.Equal("need the runbook", decision.Thought);
    }

    [Fact]
    public void ParsesAnAnswerDecision()
    {
        var decision = AgentDecisionParser.Parse(
            """{"thought":"enough evidence","action":"answer","answer":"Check the settlement queue."}""");

        Assert.Equal(AgentDecisionKind.Answer, decision.Kind);
        Assert.Equal("Check the settlement queue.", decision.Answer);
    }

    [Fact]
    public void ToleratesCodeFencesAndSurroundingProse()
    {
        var reply = """
            Sure, here is my next step:
            ```json
            {"action":"tool","tool":"get_service_health","arguments":{"service":"payments-api"}}
            ```
            """;

        var decision = AgentDecisionParser.Parse(reply);

        Assert.Equal(AgentDecisionKind.Tool, decision.Kind);
        Assert.Equal("payments-api", decision.Arguments!["service"]);
    }

    [Fact]
    public void IgnoresBracesInsideStrings()
    {
        var decision = AgentDecisionParser.Parse(
            """{"action":"answer","answer":"The payload looked like {\"error\":\"boom\"} in the log."}""");

        Assert.Equal(AgentDecisionKind.Answer, decision.Kind);
        Assert.Contains("boom", decision.Answer);
    }

    [Fact]
    public void StringifiesNonStringArguments()
    {
        var decision = AgentDecisionParser.Parse(
            """{"action":"tool","tool":"get_service_health","arguments":{"limit":5,"all":true}}""");

        Assert.Equal("5", decision.Arguments!["limit"]);
        Assert.Equal("true", decision.Arguments!["all"]);
    }

    [Fact]
    public void RejectsAnEmptyAnswer()
    {
        var decision = AgentDecisionParser.Parse("""{"action":"answer","answer":"  "}""");

        Assert.Equal(AgentDecisionKind.Invalid, decision.Kind);
        Assert.NotNull(decision.Error);
    }

    [Fact]
    public void RejectsAnUnknownAction()
    {
        var decision = AgentDecisionParser.Parse("""{"action":"delete_everything"}""");

        Assert.Equal(AgentDecisionKind.Invalid, decision.Kind);
    }

    [Fact]
    public void RejectsProseWithoutJson()
    {
        var decision = AgentDecisionParser.Parse("I would restart the service.");

        Assert.Equal(AgentDecisionKind.Invalid, decision.Kind);
    }

    [Fact]
    public void RejectsMalformedJson()
    {
        var decision = AgentDecisionParser.Parse("""{"action":"tool","tool":}""");

        Assert.Equal(AgentDecisionKind.Invalid, decision.Kind);
    }
}
