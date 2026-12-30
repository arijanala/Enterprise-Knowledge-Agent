namespace KnowledgeAgent.Domain;

// Values are persisted as integers, so new statuses are appended rather than inserted.
public enum PlaybookStatus { Draft, Published, Retired }

/// <summary>
/// How one tool is expected to be gated inside a playbook. A playbook may keep or add a human
/// approval requirement; it can never remove a privileged tool's approval requirement.
/// </summary>
public sealed record PlaybookApprovalExpectation(string Tool, string Mode);

/// <summary>
/// A read-only step that must be observed after a privileged action before the run may claim
/// recovery. <see cref="Evidence"/> is a short human-readable description of the expected evidence.
/// </summary>
public sealed record PlaybookVerificationStep(string Tool, string Evidence);

/// <summary>An administrator-managed IT incident playbook. Published versions are immutable.</summary>
public sealed record PlaybookRecord(
    Guid Id,
    string TenantId,
    string Name,
    int Version,
    string Service,
    string GoalTemplate,
    string[] AllowedTools,
    string[] RequiredEvidenceSources,
    PlaybookApprovalExpectation[] ApprovalExpectations,
    PlaybookVerificationStep[] VerificationSteps,
    PlaybookStatus Status,
    string CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? PublishedAt = null,
    string? PublishedBy = null,
    DateTimeOffset? RetiredAt = null,
    string? ValidationSummary = null);

/// <summary>
/// The resolved, immutable configuration a run retains when it starts from a published playbook.
/// It cannot reference scripts, URLs, credentials or provider configuration.
/// </summary>
public sealed record PlaybookSnapshot(
    Guid PlaybookId,
    string Name,
    int Version,
    string Service,
    string GoalTemplate,
    string[] AllowedTools,
    string[] RequiredEvidenceSources,
    PlaybookApprovalExpectation[] ApprovalExpectations,
    PlaybookVerificationStep[] VerificationSteps)
{
    public static PlaybookSnapshot From(PlaybookRecord playbook) => new(
        playbook.Id, playbook.Name, playbook.Version, playbook.Service, playbook.GoalTemplate,
        playbook.AllowedTools, playbook.RequiredEvidenceSources,
        playbook.ApprovalExpectations, playbook.VerificationSteps);

    public string ResolveGoal() =>
        GoalTemplate.Replace("{service}", Service, StringComparison.Ordinal);
}
