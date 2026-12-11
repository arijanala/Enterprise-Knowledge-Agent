using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;

namespace KnowledgeAgent.UnitTests;

/// <summary>
/// The event stream keeps a cursor per connection and asks only for steps past it, so a run left
/// open on a dashboard does not reload the whole trajectory on every poll.
/// </summary>
public sealed class AgentStreamCursorTests
{
    [Fact]
    public async Task StepsAfterTheCursorReturnsOnlyNewerRows()
    {
        var store = new InMemoryAgentRunStore();
        var runId = Guid.NewGuid();
        for (var value = 1; value <= 4; value++)
        {
            await store.AppendStepAsync(new AgentStep(Guid.NewGuid(), runId, value,
                AgentStepKind.Thought, $"step {value}", CreatedAt: DateTimeOffset.UtcNow), default);
        }

        var steps = await store.ListStepsAfterAsync(runId, 2, default);

        Assert.Equal(new[] { 3, 4 }, steps.Select(step => step.Sequence));
        Assert.Empty(await store.ListStepsAfterAsync(runId, 4, default));
        Assert.Empty(await store.ListStepsAfterAsync(Guid.NewGuid(), 0, default));
    }

    [Fact]
    public async Task RunStateIsTenantScopedAndCarriesTheStatus()
    {
        var store = new InMemoryAgentRunStore();
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        await store.SaveRunAsync(new AgentRun(runId, "tenant-a", "alice", "check payments-api",
            AgentRunStatus.WaitingForApproval, StepsUsed: 2, MaxSteps: 8, CreatedAt: now, UpdatedAt: now), default);

        var state = await store.GetRunStateAsync(runId, "tenant-a", default);

        Assert.NotNull(state);
        Assert.Equal(AgentRunStatus.WaitingForApproval, state!.Status);
        Assert.Equal(now, state.UpdatedAt);
        Assert.Null(await store.GetRunStateAsync(runId, "tenant-b", default));
    }
}
