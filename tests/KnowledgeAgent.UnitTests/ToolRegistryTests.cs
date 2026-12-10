using KnowledgeAgent.Application.Agent;

namespace KnowledgeAgent.UnitTests;

public sealed class ToolRegistryTests
{
    [Fact]
    public void FindsToolsCaseInsensitively()
    {
        var registry = new ToolRegistry([new StubTool("search_runbooks")]);

        Assert.NotNull(registry.Find("SEARCH_RUNBOOKS"));
        Assert.NotNull(registry.Find(" search_runbooks "));
        Assert.Null(registry.Find("missing_tool"));
        Assert.Null(registry.Find(""));
    }

    [Fact]
    public void RejectsDuplicateNamesAtStartup()
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
            new ToolRegistry([new StubTool("restart_service"), new StubTool("Restart_Service")]));

        Assert.Contains("Duplicate agent tool", error.Message);
    }

    [Fact]
    public void ListsEveryDescriptor()
    {
        var registry = new ToolRegistry([new StubTool("search_runbooks"), new StubTool("restart_service", requiresApproval: true)]);

        var descriptors = registry.List();

        Assert.Equal(2, descriptors.Count);
        Assert.Contains(descriptors, descriptor => descriptor.Name == "restart_service" && descriptor.RequiresApproval);
    }
}
