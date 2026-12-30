using System.Text.Json;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Application.Agent;

/// <summary>
/// Shared read-only reconciliation and timeline text for ambiguous privileged actions. The helper
/// never calls a write path: it only asks the tool's optional <see cref="IActionReconciler"/> to
/// read the target state, and it records clear evidence that a matching target state is an
/// observation after an ambiguous result, not proof that the original call succeeded.
/// </summary>
public static class ActionReconciliationRunner
{
    public static async Task<ActionReconciliationEvidence> ReconcileAsync(
        IToolRegistry? tools, ActionRecord action, ToolInvocationContext context,
        TimeProvider clock, ILogger logger, CancellationToken ct)
    {
        if (tools?.Find(action.ToolName) is not IActionReconciler reconciler)
        {
            return new ActionReconciliationEvidence(
                false, null,
                $"The tool '{action.ToolName}' has no safe read-only reconciliation method; the outcome remains unknown.",
                "none", clock.GetUtcNow());
        }

        try
        {
            var arguments = DeserializeArguments(action.Arguments);
            return await reconciler.ReconcileAsync(arguments, context, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ActionReconciliationEvidence(
                false, null,
                "Reconciliation was cancelled before the target state could be read; the outcome remains unknown.",
                "reconciliation", clock.GetUtcNow());
        }
        catch (Exception ex)
        {
            logger.LogWarning(
                "Action reconciliation for tool {Tool} failed: {ErrorType}", action.ToolName, ex.GetType().Name);
            return new ActionReconciliationEvidence(
                false, null,
                $"Reconciliation could not read the target state ({ex.GetType().Name}); the outcome remains unknown.",
                "reconciliation", clock.GetUtcNow());
        }
    }

    public static IReadOnlyDictionary<string, string> DeserializeArguments(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json)
                   ?? new Dictionary<string, string>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, string>();
        }
    }
}

public static class ActionOutcomeFormatter
{
    public static string Format(
        ActionRecord action, string approvedBy, ToolResult? result, int? observationSequence)
    {
        var resultText = result?.Observation ?? action.ResultSummary
            ?? "No response was recorded before the worker stopped.";
        var observation = observationSequence is null ? string.Empty : $" (observation #{observationSequence})";
        var dispatch = action.DispatchStartedAt is { } started
            ? started.ToString("u")
            : "unknown";

        return action.State switch
        {
            ActionExecutionState.ConfirmedSuccess =>
                $"Action '{action.ToolName}' was approved by '{approvedBy}' and executed once. " +
                $"Approval {action.ApprovalId} was consumed; dispatch started at {dispatch} " +
                $"(operation {action.OperationId}). Integration result: succeeded. {resultText}{observation}",
            ActionExecutionState.KnownFailure =>
                $"Action '{action.ToolName}' was approved by '{approvedBy}' and executed once. " +
                $"Approval {action.ApprovalId} was consumed; dispatch started at {dispatch} " +
                $"(operation {action.OperationId}). Integration result: failed (known failure). " +
                $"No automatic retry was performed. {resultText}{observation}",
            ActionExecutionState.OutcomeUnknown =>
                $"Outcome unknown for action '{action.ToolName}'. It was approved by '{approvedBy}'. " +
                $"The approval was consumed and dispatch started at {dispatch} (operation {action.OperationId}); " +
                $"no automatic retry was performed. Returned result: ambiguous ({resultText}){observation}. " +
                FormatReconciliation(action.Reconciliation) +
                " The outcome remains unknown; an operator or human decision is required before any new write.",
            _ =>
                $"Action '{action.ToolName}' is recorded as {action.State} (operation {action.OperationId}); " +
                $"approval {action.ApprovalId} was approved by '{approvedBy}'."
        };
    }

    public static string FormatReconciliation(ActionReconciliationEvidence? reconciliation)
    {
        if (reconciliation is null)
            return "Reconciliation: no evidence recorded; the outcome remains unknown.";

        if (!reconciliation.StateObserved)
        {
            return $"Reconciliation: target state could not be determined. {reconciliation.Summary} " +
                   $"Source: {reconciliation.Source}; observed at {reconciliation.ObservedAt:u}. " +
                   "The outcome remains unknown and an operator or human decision is required before any new write.";
        }

        var requested = reconciliation.RequestedStateObserved switch
        {
            true => "yes",
            false => "no",
            null => "unknown"
        };
        var replicas = reconciliation.DesiredReplicas is not null || reconciliation.ReadyReplicas is not null
            ? $" Observed desired replicas: {reconciliation.DesiredReplicas?.ToString() ?? "unknown"}; " +
              $"observed ready replicas: {reconciliation.ReadyReplicas?.ToString() ?? "unknown"} (ready state is separate)."
            : string.Empty;
        return "Reconciliation observed target state after the ambiguous result; this does not confirm " +
               $"that the original call succeeded. Source: {reconciliation.Source}; " +
               $"observed at {reconciliation.ObservedAt:u}; requested desired state observed: {requested}.{replicas} " +
               $"{reconciliation.Summary}";
    }
}
