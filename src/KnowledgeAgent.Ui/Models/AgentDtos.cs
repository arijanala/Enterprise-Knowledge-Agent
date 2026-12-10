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
    DateTimeOffset? CompletedAt);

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

public sealed record AgentRunDetailDto(
    AgentRunDto Run,
    IReadOnlyList<AgentStepDto> Steps,
    IReadOnlyList<ApprovalDto> Approvals);
