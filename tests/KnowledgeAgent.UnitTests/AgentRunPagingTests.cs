using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// The run list pages by offset, so an administrator can reach runs older than the newest page.
/// Each page is one query with a Skip before the Take, and a page past the end is empty rather
/// than an error.
/// </summary>
public sealed class AgentRunPagingTests
{
    [Fact]
    public async Task SkipPagesThroughOlderRunsWithoutOverlap()
    {
        var store = new InMemoryAgentRunStore();
        var now = DateTimeOffset.UtcNow;
        for (var index = 0; index < 5; index++)
        {
            await store.SaveRunAsync(new AgentRun(Guid.NewGuid(), "tenant-a", "alice", $"goal {index}",
                AgentRunStatus.Completed, StepsUsed: 1, MaxSteps: 8,
                CreatedAt: now.AddMinutes(-index), UpdatedAt: now.AddMinutes(-index)), default);
        }

        var first = await store.ListRunsAsync("tenant-a", new AgentRunQuery(Take: 2), default);
        var second = await store.ListRunsAsync("tenant-a", new AgentRunQuery(Take: 2, Skip: 2), default);
        var third = await store.ListRunsAsync("tenant-a", new AgentRunQuery(Take: 2, Skip: 4), default);

        Assert.Equal(new[] { "goal 0", "goal 1" }, first.Select(run => run.Goal));
        Assert.Equal(new[] { "goal 2", "goal 3" }, second.Select(run => run.Goal));
        Assert.Equal(new[] { "goal 4" }, third.Select(run => run.Goal));

        // Past the end is an empty page, not an exception, and a negative skip is treated as zero.
        Assert.Empty(await store.ListRunsAsync("tenant-a", new AgentRunQuery(Take: 2, Skip: 40), default));
        Assert.Equal(first.Select(run => run.Goal),
            (await store.ListRunsAsync("tenant-a", new AgentRunQuery(Take: 2, Skip: -5), default))
            .Select(run => run.Goal));

        // Paging never crosses a tenant boundary.
        Assert.Empty(await store.ListRunsAsync("tenant-b", new AgentRunQuery(Take: 2, Skip: 1), default));
    }

    [Fact]
    public async Task CountRunsIgnoresPagingAndFollowsTheFilters()
    {
        var store = new InMemoryAgentRunStore();
        var now = DateTimeOffset.UtcNow;
        var statuses = new[]
        {
            AgentRunStatus.Completed, AgentRunStatus.Completed, AgentRunStatus.Completed,
            AgentRunStatus.Failed, AgentRunStatus.Failed
        };
        for (var index = 0; index < statuses.Length; index++)
        {
            await store.SaveRunAsync(new AgentRun(
                Guid.NewGuid(), "tenant-a", index % 2 == 0 ? "alice" : "bob", $"goal {index}",
                statuses[index], StepsUsed: 1, MaxSteps: 8,
                CreatedAt: now.AddMinutes(-index), UpdatedAt: now.AddMinutes(-index)), default);
        }

        // The pager asks for the total of the filtered history, not of one page.
        Assert.Equal(5, await store.CountRunsAsync("tenant-a", new AgentRunQuery(Take: 2, Skip: 4), default));
        Assert.Equal(3, await store.CountRunsAsync("tenant-a",
            new AgentRunQuery(Status: AgentRunStatus.Completed), default));
        Assert.Equal(2, await store.CountRunsAsync("tenant-a", new AgentRunQuery(CreatedBy: "bob"), default));
        Assert.Equal(0, await store.CountRunsAsync("tenant-b", new AgentRunQuery(), default));
    }
}
