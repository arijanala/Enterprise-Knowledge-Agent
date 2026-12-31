using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure;

/// <summary>
/// Durable queue front for agent runs. Enqueue only writes a row: no model call happens in the
/// request that accepts the goal, so a slow model cannot time out the caller.
/// </summary>
public sealed class AgentRunQueue(
    IAgentRunStore runs,
    IOptions<AgentOptions> options,
    TimeProvider clock,
    IModelSelectionService? modelSelection = null) : IAgentRunQueue
{
    public async Task<AgentRun> EnqueueAsync(
        StartAgentRun command, string userId, AccessScope scope, CancellationToken ct)
    {
        var settings = options.Value;
        var goal = (command.Goal ?? string.Empty).Trim();
        if (goal.Length < AgentRunner.MinGoalLength || goal.Length > settings.MaxGoalChars)
            throw new DocumentValidationException(
                $"A goal must be between {AgentRunner.MinGoalLength} and {settings.MaxGoalChars} characters.");

        var now = clock.GetUtcNow();
        var model = modelSelection is null ? null : await modelSelection.GetActiveModelAsync(ct);
        var playbook = command.Playbook;
        var run = new AgentRun(
            Guid.NewGuid(), scope.TenantId, userId, goal, AgentRunStatus.Queued,
            StepsUsed: 0, MaxSteps: settings.MaxSteps, CreatedAt: now, UpdatedAt: now,
            ScopeUserIds: scope.UserIds.ToArray(),
            ScopeGroups: scope.Groups.ToArray(),
            ScopeRoles: scope.Roles.ToArray(),
            ScopeIsAdministrator: scope.IsAdministrator,
            Model: model,
            PlaybookId: playbook?.PlaybookId,
            PlaybookName: playbook?.Name,
            PlaybookVersion: playbook?.Version,
            Playbook: playbook,
            CreatedByDisplayName: command.CreatedByDisplayName);

        await runs.SaveRunAsync(run, ct);
        AgentTelemetry.RunsStarted.Add(1);
        return run;
    }

    public Task<AgentRun?> ClaimNextAsync(CancellationToken ct) =>
        runs.TryClaimQueuedAsync(clock.GetUtcNow(), ct);
}
