namespace KnowledgeAgent.Ui.Models;

/// <summary>
/// Display-only status labels and visual tones shared by the UI. The API status strings stay
/// unchanged; these helpers only map them to readable text and consistent badge classes.
/// </summary>
public static class UiStatus
{
    public const string ToneOk = "ok";
    public const string ToneWarn = "warn";
    public const string ToneDanger = "danger";
    public const string ToneInfo = "info";
    public const string ToneNeutral = "neutral";

    public static string BadgeClass(string? tone) => tone switch
    {
        ToneOk => "badge badge-ok",
        ToneWarn => "badge badge-warn",
        ToneDanger => "badge badge-danger",
        ToneInfo => "badge badge-info",
        _ => "badge"
    };

    public static string RunTone(string? status) => status switch
    {
        "Completed" => ToneOk,
        "Failed" => ToneDanger,
        "WaitingForApproval" => ToneWarn,
        "Running" => ToneInfo,
        "Queued" => ToneNeutral,
        "Cancelled" => ToneNeutral,
        _ => ToneNeutral
    };

    public static string RunLabel(string? status) => status switch
    {
        "Queued" => "Queued",
        "Running" => "Running",
        "WaitingForApproval" => "Waiting for approval",
        "Completed" => "Completed",
        "Failed" => "Failed",
        "Cancelled" => "Cancelled",
        _ => status ?? "Unknown"
    };

    public static string ActionTone(string? state) => state switch
    {
        "ConfirmedSuccess" => ToneOk,
        "KnownFailure" => ToneDanger,
        "OutcomeUnknown" => ToneDanger,
        "ApprovedNotStarted" => ToneWarn,
        "DispatchStarted" => ToneWarn,
        _ => ToneNeutral
    };

    public static string ActionLabel(string? state) => state switch
    {
        "ApprovedNotStarted" => "Approved, not started",
        "DispatchStarted" => "Dispatch started",
        "ConfirmedSuccess" => "Confirmed success",
        "KnownFailure" => "Known failure",
        "OutcomeUnknown" => "Outcome unknown",
        _ => state ?? "Unknown"
    };

    public static string StepTone(string? kind) => kind switch
    {
        "ToolCall" => ToneInfo,
        "Approval" => ToneWarn,
        "Guardrail" => ToneDanger,
        "Answer" => ToneOk,
        "ActionOutcome" => ToneOk,
        "SubAgent" => ToneInfo,
        _ => ToneNeutral
    };

    public static string StepLabel(string? kind) => kind switch
    {
        "Thought" => "Plan",
        "ToolCall" => "Tool call",
        "Observation" => "Observation",
        "Answer" => "Answer",
        "Guardrail" => "Guardrail",
        "Approval" => "Approval",
        "SubAgent" => "Sub-agent",
        "ActionOutcome" => "Action outcome",
        _ => kind ?? "Step"
    };

    public static string StepClass(string? kind) => kind switch
    {
        "Thought" => "step-thought",
        "ToolCall" => "step-toolcall",
        "Observation" => "step-observation",
        "Answer" => "step-answer",
        "Guardrail" => "step-guardrail",
        "Approval" => "step-approval",
        "SubAgent" => "step-subagent",
        "ActionOutcome" => "step-actionoutcome",
        _ => "step-observation"
    };

    public static string PlaybookTone(string? status) => status switch
    {
        "Published" => ToneOk,
        "Draft" => ToneWarn,
        "Retired" => ToneNeutral,
        _ => ToneNeutral
    };

    public static string DocumentTone(string? state) => state switch
    {
        "Ready" => ToneOk,
        "Failed" => ToneDanger,
        "Processing" => ToneInfo,
        "Pending" => ToneWarn,
        "Deleting" => ToneDanger,
        _ => ToneNeutral
    };

    public static string ServiceTone(string? status) => status?.ToLowerInvariant() switch
    {
        "healthy" or "ok" or "up" => ToneOk,
        "degraded" or "warn" or "warning" or "slow" or "partial" => ToneWarn,
        "down" or "outage" or "unavailable" or "failed" => ToneDanger,
        _ => ToneNeutral
    };

    public static string SeverityTone(string? severity) => severity switch
    {
        "SEV-1" or "SEV-2" => ToneDanger,
        "SEV-3" => ToneWarn,
        _ => ToneNeutral
    };

    public static string TicketTone(string? status) =>
        string.Equals(status, "resolved", StringComparison.OrdinalIgnoreCase) ? ToneOk : ToneWarn;

    public static string TestTone(string? status) =>
        string.Equals(status, "Success", StringComparison.OrdinalIgnoreCase) ? ToneOk : ToneDanger;

    public static string IncidentAvailabilityTone(string? status) => status?.ToLowerInvariant() switch
    {
        "unavailable" => ToneDanger,
        "unsupported" => ToneWarn,
        _ => ToneOk
    };

    /// <summary>Compact duration for approval expiry, e.g. "3 d 2 h" instead of raw seconds.</summary>
    public static string Duration(long? seconds)
    {
        if (seconds is null) return string.Empty;
        var total = Math.Max(0, seconds.Value);
        if (total >= 86400)
        {
            var days = total / 86400;
            var hours = total % 86400 / 3600;
            return hours > 0 ? $"{days} d {hours} h" : $"{days} d";
        }
        if (total >= 3600)
        {
            var hours = total / 3600;
            var minutes = total % 3600 / 60;
            return minutes > 0 ? $"{hours} h {minutes} min" : $"{hours} h";
        }
        return total >= 60 ? $"{total / 60} min" : $"{total} s";
    }
}
