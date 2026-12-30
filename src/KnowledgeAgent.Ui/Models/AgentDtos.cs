namespace KnowledgeAgent.Ui.Models;

public sealed record AgentRunDto(
    Guid Id,
    string Status,
    string Goal,
    string? Answer,
    string? FailureReason,
    int StepsUsed,
    int MaxSteps,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<string>? SharedGroups = null);

public sealed record AgentStepDto(
    Guid Id,
    int Sequence,
    string Kind,
    string Summary,
    string? ToolName,
    string? ToolArguments,
    string? ToolResult,
    DateTimeOffset CreatedAt);

public sealed record ApprovalDto(
    Guid Id,
    Guid RunId,
    string ToolName,
    string Arguments,
    string RequestedBy,
    string Decision,
    DateTimeOffset CreatedAt,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Comment,
    DateTimeOffset? ExecutedAt);

public sealed record ApprovalEvidenceDto(string Kind, string Title, string Detail);

public sealed record ApprovalContextDto(
    Guid Id,
    Guid RunId,
    string Goal,
    string ToolName,
    string Arguments,
    string RequestedBy,
    DateTimeOffset RequestedAt,
    DateTimeOffset? ExpiresAt,
    long? SecondsUntilExpiry,
    string Impact,
    bool Reversible,
    IReadOnlyList<string> PriorTools,
    IReadOnlyList<ApprovalEvidenceDto> Evidence,
    string Decision,
    string? DecidedBy,
    DateTimeOffset? DecidedAt,
    string? Comment,
    DateTimeOffset? ExecutedAt,
    string? PolicyEnvironment = null,
    string? PolicyRule = null,
    string? PolicySummary = null,
    bool PolicyAllowed = true,
    string? PolicyReason = null);

public sealed record ActionReconciliationDto(
    bool StateObserved,
    bool? RequestedStateObserved,
    string Summary,
    string Source,
    DateTimeOffset ObservedAt,
    int? DesiredReplicas,
    int? ReadyReplicas);

public sealed record ActionDto(
    Guid Id,
    string OperationId,
    Guid ApprovalId,
    string ToolName,
    string State,
    DateTimeOffset CreatedAt,
    DateTimeOffset? DispatchStartedAt,
    DateTimeOffset? CompletedAt,
    string? ResultSummary,
    ActionReconciliationDto? Reconciliation);

public sealed record RunCountDto(int Total);

public sealed record AgentRunDetailDto(
    AgentRunDto Run,
    IReadOnlyList<AgentStepDto> Steps,
    IReadOnlyList<ApprovalDto> Approvals,
    IReadOnlyList<ActionDto>? Actions = null);
