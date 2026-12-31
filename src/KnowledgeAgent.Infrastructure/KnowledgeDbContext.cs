using KnowledgeAgent.Application;
using KnowledgeAgent.Domain;
using Microsoft.EntityFrameworkCore;

namespace KnowledgeAgent.Infrastructure;

public sealed class KnowledgeDbContext(DbContextOptions<KnowledgeDbContext> options) : DbContext(options)
{
    public DbSet<DocumentRow> Documents => Set<DocumentRow>();
    public DbSet<GrantRow> Grants => Set<GrantRow>();
    public DbSet<OutboxRow> Outbox => Set<OutboxRow>();
    public DbSet<AuditEventRow> AuditEvents => Set<AuditEventRow>();
    public DbSet<AgentRunRow> AgentRuns => Set<AgentRunRow>();
    public DbSet<AgentStepRow> AgentSteps => Set<AgentStepRow>();
    public DbSet<ApprovalRow> AgentApprovals => Set<ApprovalRow>();
    public DbSet<ActionRecordRow> AgentActions => Set<ActionRecordRow>();
    public DbSet<ServiceHealthRow> ServiceHealth => Set<ServiceHealthRow>();
    public DbSet<IncidentTicketRow> IncidentTickets => Set<IncidentTicketRow>();
    public DbSet<ModelSettingsRow> ModelSettings => Set<ModelSettingsRow>();
    public DbSet<PlaybookRow> Playbooks => Set<PlaybookRow>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<DocumentRow>(e =>
        {
            e.ToTable("documents");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(512).IsRequired();
            e.Property(x => x.Department).HasMaxLength(128).IsRequired();
            e.Property(x => x.StorageKey).HasMaxLength(1024).IsRequired();
            e.Property(x => x.ContentType).HasMaxLength(256);
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.FailureReason).HasMaxLength(1024);
            e.Property(x => x.State).HasConversion<int>();
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => new { x.State, x.CreatedAt });
            e.HasIndex(x => new { x.TenantId, x.ContentHash }).IsUnique().HasFilter("\"ContentHash\" IS NOT NULL");
        });

        b.Entity<GrantRow>(e =>
        {
            e.ToTable("document_grants");
            e.HasKey(x => new { x.DocumentId, x.PrincipalType, x.PrincipalId });
            e.Property(x => x.PrincipalId).HasMaxLength(256).IsRequired();
            e.Property(x => x.PrincipalType).HasConversion<int>();
            e.Property(x => x.Permission).HasConversion<int>();
            e.HasOne<DocumentRow>().WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.PrincipalType, x.PrincipalId });
        });

        b.Entity<OutboxRow>(e =>
        {
            e.ToTable("outbox_messages");
            e.HasKey(x => x.Id);
            e.Property(x => x.Type).HasConversion<int>();
            e.Property(x => x.Payload).HasColumnType("text").IsRequired();
            e.Property(x => x.LastError).HasMaxLength(1024);
            e.HasIndex(x => new { x.ProcessedAt, x.NextAttemptAt });
        });

        b.Entity<AuditEventRow>(e =>
        {
            e.ToTable("audit_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.ActorId).HasMaxLength(256).IsRequired();
            e.Property(x => x.ActorDisplayName).HasMaxLength(256);
            e.Property(x => x.Action).HasMaxLength(64).IsRequired();
            e.Property(x => x.ResourceType).HasMaxLength(32).IsRequired();
            e.Property(x => x.ResourceId).HasMaxLength(256);
            e.Property(x => x.Detail).HasMaxLength(1024);
            e.Property(x => x.CorrelationId).HasMaxLength(64);
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => x.CreatedAt);
        });

        b.Entity<AgentRunRow>(e =>
        {
            e.ToTable("agent_runs");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();
            e.Property(x => x.CreatedByDisplayName).HasMaxLength(256);
            e.Property(x => x.Goal).HasColumnType("text").IsRequired();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.Answer).HasColumnType("text");
            e.Property(x => x.FailureReason).HasMaxLength(64);
            e.Property(x => x.ScopeUserIds).HasColumnType("text[]");
            e.Property(x => x.ScopeGroups).HasColumnType("text[]");
            e.Property(x => x.ScopeRoles).HasColumnType("text[]");
            e.Property(x => x.SharedGroups).HasColumnType("text[]");
            e.Property(x => x.Model).HasMaxLength(128);
            e.Property(x => x.PlaybookName).HasMaxLength(128);
            e.Property(x => x.PlaybookSnapshot).HasColumnType("text");
            e.HasIndex(x => new { x.TenantId, x.CreatedAt });
            e.HasIndex(x => new { x.TenantId, x.Status });
        });

        b.Entity<AgentStepRow>(e =>
        {
            e.ToTable("agent_steps");
            e.HasKey(x => x.Id);
            e.Property(x => x.Summary).HasColumnType("text").IsRequired();
            e.Property(x => x.ToolName).HasMaxLength(64);
            e.Property(x => x.ToolArguments).HasColumnType("text");
            e.Property(x => x.ToolResult).HasColumnType("text");
            e.Property(x => x.Kind).HasConversion<int>();
            e.HasOne<AgentRunRow>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => new { x.RunId, x.Sequence }).IsUnique();
        });

        b.Entity<ApprovalRow>(e =>
        {
            e.ToTable("agent_approvals");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.ToolName).HasMaxLength(64).IsRequired();
            e.Property(x => x.ArgumentsHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Arguments).HasColumnType("text").IsRequired();
            e.Property(x => x.RequestedBy).HasMaxLength(256).IsRequired();
            e.Property(x => x.RequestedByDisplayName).HasMaxLength(256);
            e.Property(x => x.Decision).HasConversion<int>();
            e.Property(x => x.DecidedBy).HasMaxLength(256);
            e.Property(x => x.DecidedByDisplayName).HasMaxLength(256);
            e.Property(x => x.Comment).HasMaxLength(1024);
            e.Property(x => x.PolicyFingerprint).HasMaxLength(64);
            e.HasOne<AgentRunRow>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            // One decision per distinct invocation; re-requesting the same call reuses the decision.
            e.HasIndex(x => new { x.RunId, x.ToolName, x.ArgumentsHash }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Decision });
        });

        b.Entity<ActionRecordRow>(e =>
        {
            e.ToTable("agent_action_records");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.ToolName).HasMaxLength(64).IsRequired();
            e.Property(x => x.ArgumentsHash).HasMaxLength(64).IsRequired();
            e.Property(x => x.Arguments).HasColumnType("text").IsRequired();
            e.Property(x => x.PolicyFingerprint).HasMaxLength(64).IsRequired();
            e.Property(x => x.State).HasConversion<int>();
            e.Property(x => x.ResultSummary).HasColumnType("text");
            e.Property(x => x.ReconciliationSummary).HasColumnType("text");
            e.Property(x => x.ReconciliationSource).HasMaxLength(128);
            e.HasOne<AgentRunRow>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
            // One durable intent per approval and policy fingerprint. A policy change closes the old
            // unstarted record as KnownFailure before a fresh approval can create a new one.
            e.HasIndex(x => new { x.ApprovalId, x.PolicyFingerprint }).IsUnique();
            e.HasIndex(x => new { x.State, x.DispatchStartedAt });
            e.HasIndex(x => x.RunId);
        });

        b.Entity<ServiceHealthRow>(e =>
        {
            e.ToTable("service_health");
            e.HasKey(x => new { x.TenantId, x.Name });
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.Status).HasMaxLength(32).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(1024).IsRequired();
        });

        b.Entity<ModelSettingsRow>(e =>
        {
            e.ToTable("model_settings");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasMaxLength(64);
            e.Property(x => x.SelectedModel).HasMaxLength(128);
            e.Property(x => x.LastTestModel).HasMaxLength(128);
            e.Property(x => x.LastTestRoute).HasMaxLength(64);
            e.Property(x => x.LastTestMessage).HasColumnType("text");
        });

        b.Entity<PlaybookRow>(e =>
        {
            e.ToTable("playbooks");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
            e.Property(x => x.Service).HasMaxLength(128).IsRequired();
            e.Property(x => x.GoalTemplate).HasColumnType("text").IsRequired();
            e.Property(x => x.AllowedTools).HasColumnType("text[]");
            e.Property(x => x.RequiredEvidenceSources).HasColumnType("text[]");
            e.Property(x => x.ApprovalExpectationsJson).HasColumnType("text").IsRequired();
            e.Property(x => x.VerificationStepsJson).HasColumnType("text").IsRequired();
            e.Property(x => x.Status).HasConversion<int>();
            e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();
            e.Property(x => x.PublishedBy).HasMaxLength(256);
            e.Property(x => x.ValidationSummary).HasColumnType("text");
            e.HasIndex(x => new { x.TenantId, x.Name, x.Version }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Status });
        });

        b.Entity<IncidentTicketRow>(e =>
        {
            e.ToTable("incident_tickets");
            e.HasKey(x => x.Id);
            e.Property(x => x.TenantId).HasMaxLength(128).IsRequired();
            e.Property(x => x.Reference).HasMaxLength(32).IsRequired();
            e.Property(x => x.Service).HasMaxLength(128).IsRequired();
            e.Property(x => x.Severity).HasMaxLength(16).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(1024).IsRequired();
            e.Property(x => x.Status).HasMaxLength(16).IsRequired();
            e.Property(x => x.CreatedBy).HasMaxLength(256).IsRequired();
            e.Property(x => x.CreatedByDisplayName).HasMaxLength(256);
            e.Property(x => x.ResolvedBy).HasMaxLength(256);
            e.Property(x => x.ResolvedByDisplayName).HasMaxLength(256);
            e.HasIndex(x => new { x.TenantId, x.Reference }).IsUnique();
            e.HasIndex(x => new { x.TenantId, x.Status, x.Service });
        });
    }
}

public sealed class DocumentRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Department { get; set; } = "";
    public string StorageKey { get; set; } = "";
    public DocumentState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? ContentType { get; set; }
    public long SizeBytes { get; set; }
    public string? ContentHash { get; set; }
    public string? FailureReason { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? ProcessingStartedAt { get; set; }
}

public sealed class GrantRow
{
    public Guid DocumentId { get; set; }
    public PrincipalType PrincipalType { get; set; }
    public string PrincipalId { get; set; } = "";
    public PermissionLevel Permission { get; set; }
}

public sealed class OutboxRow
{
    public Guid Id { get; set; }
    public OutboxMessageType Type { get; set; }
    public string Payload { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? ProcessedAt { get; set; }
    public int Attempts { get; set; }
    public DateTimeOffset NextAttemptAt { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }
    public string? LastError { get; set; }
}

public sealed class AuditEventRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string? ActorDisplayName { get; set; }
    public string Action { get; set; } = "";
    public string ResourceType { get; set; } = "";
    public string? ResourceId { get; set; }
    public string? Detail { get; set; }
    public string? CorrelationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class AgentRunRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public string? CreatedByDisplayName { get; set; }
    public string Goal { get; set; } = "";
    public AgentRunStatus Status { get; set; }
    public int StepsUsed { get; set; }
    public int MaxSteps { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? Answer { get; set; }
    public string? FailureReason { get; set; }
    public string[]? ScopeUserIds { get; set; }
    public string[]? ScopeGroups { get; set; }
    public string[]? ScopeRoles { get; set; }
    public bool ScopeIsAdministrator { get; set; }
    public string[]? SharedGroups { get; set; }
    public string? Model { get; set; }
    public Guid? PlaybookId { get; set; }
    public string? PlaybookName { get; set; }
    public int? PlaybookVersion { get; set; }
    public string? PlaybookSnapshot { get; set; }
}

public sealed class AgentStepRow
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public int Sequence { get; set; }
    public AgentStepKind Kind { get; set; }
    public string Summary { get; set; } = "";
    public string? ToolName { get; set; }
    public string? ToolArguments { get; set; }
    public string? ToolResult { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}

public sealed class ApprovalRow
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public string TenantId { get; set; } = "";
    public string ToolName { get; set; } = "";
    public string ArgumentsHash { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public string? RequestedByDisplayName { get; set; }
    public ApprovalDecision Decision { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? DecidedBy { get; set; }
    public string? DecidedByDisplayName { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? Comment { get; set; }
    public DateTimeOffset? ExecutedAt { get; set; }
    public string? PolicyFingerprint { get; set; }
}

public sealed class ActionRecordRow
{
    public Guid Id { get; set; }
    public Guid RunId { get; set; }
    public string TenantId { get; set; } = "";
    public Guid ApprovalId { get; set; }
    public string ToolName { get; set; } = "";
    public string Arguments { get; set; } = "";
    public string ArgumentsHash { get; set; } = "";
    public string PolicyFingerprint { get; set; } = "";
    public ActionExecutionState State { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public DateTimeOffset? DispatchStartedAt { get; set; }
    public DateTimeOffset? CompletedAt { get; set; }
    public string? ResultSummary { get; set; }
    public bool? ReconciliationStateObserved { get; set; }
    public bool? RequestedStateObserved { get; set; }
    public string? ReconciliationSummary { get; set; }
    public string? ReconciliationSource { get; set; }
    public DateTimeOffset? ReconciledAt { get; set; }
    public int? ObservedDesiredReplicas { get; set; }
    public int? ObservedReadyReplicas { get; set; }
}

public sealed class ServiceHealthRow
{
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Status { get; set; } = "";
    public string Summary { get; set; } = "";
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? LastRestartAt { get; set; }
}

public sealed class ModelSettingsRow
{
    public string Id { get; set; } = "default";
    public string? SelectedModel { get; set; }
    public string? LastTestModel { get; set; }
    public string? LastTestRoute { get; set; }
    public int? LastTestStatus { get; set; }
    public string? LastTestMessage { get; set; }
    public DateTimeOffset? LastTestAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}

public sealed class PlaybookRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Name { get; set; } = "";
    public int Version { get; set; }
    public string Service { get; set; } = "";
    public string GoalTemplate { get; set; } = "";
    public string[] AllowedTools { get; set; } = [];
    public string[] RequiredEvidenceSources { get; set; } = [];
    public string ApprovalExpectationsJson { get; set; } = "[]";
    public string VerificationStepsJson { get; set; } = "[]";
    public PlaybookStatus Status { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public DateTimeOffset? PublishedAt { get; set; }
    public string? PublishedBy { get; set; }
    public DateTimeOffset? RetiredAt { get; set; }
    public string? ValidationSummary { get; set; }
}

public sealed class IncidentTicketRow
{
    public Guid Id { get; set; }
    public string TenantId { get; set; } = "";
    public string Reference { get; set; } = "";
    public string Service { get; set; } = "";
    public string Severity { get; set; } = "";
    public string Summary { get; set; } = "";
    public string Status { get; set; } = "";
    public string CreatedBy { get; set; } = "";
    public string? CreatedByDisplayName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? ResolvedBy { get; set; }
    public string? ResolvedByDisplayName { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
}
