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
    IReadOnlyList<string>? SharedGroups = null,
    string? Model = null,
    Guid? PlaybookId = null,
    string? PlaybookName = null,
    int? PlaybookVersion = null,
    string? PlaybookSnapshot = null,
    string? CreatedByDisplayName = null);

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
    DateTimeOffset? ExecutedAt,
    string? RequestedByDisplayName = null,
    string? DecidedByDisplayName = null);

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
    string? PolicyReason = null,
    string? RequestedByDisplayName = null,
    string? DecidedByDisplayName = null);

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

public sealed record ModelConnectionTestDto(
    string Model,
    string Route,
    string Status,
    string Message,
    DateTimeOffset TestedAt);

public sealed record ModelSettingsDto(
    string ActiveModel,
    string DefaultModel,
    string ProviderRoute,
    string CliRoute,
    bool ModelConfigured,
    bool UsingDefaultModel,
    IReadOnlyList<string> AllowedModels,
    ModelConnectionTestDto? LastTest,
    bool CliReachable,
    string? CliDetail,
    bool ProviderConnectivityConfirmed,
    string Notice);

public sealed record PlaybookApprovalExpectationDto(string Tool, string Mode);

public sealed record PlaybookVerificationStepDto(string Tool, string Evidence);

public sealed record PlaybookDto(
    Guid Id,
    string Name,
    int Version,
    string Service,
    string GoalTemplate,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> RequiredEvidenceSources,
    IReadOnlyList<PlaybookApprovalExpectationDto> ApprovalExpectations,
    IReadOnlyList<PlaybookVerificationStepDto> VerificationSteps,
    string Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PublishedAt,
    string? PublishedBy,
    DateTimeOffset? RetiredAt,
    string? ValidationSummary);

public sealed record PlaybookValidationDto(
    bool Valid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Checks);

public sealed record PlaybookDryRunDto(
    bool SafeToPublish,
    bool WritesExecuted,
    string ResolvedGoal,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> ForbiddenTools,
    IReadOnlyList<string> RequiredEvidenceSources,
    IReadOnlyList<string> ApprovalRequiredTools,
    IReadOnlyList<string> VerificationTools,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Checks);

public sealed record PlaybookToolDto(string Name, bool RequiresApproval, bool GloballyAllowed, string Description);
