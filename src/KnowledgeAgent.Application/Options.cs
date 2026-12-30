namespace KnowledgeAgent.Application;

public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";
    public long MaxFileBytes { get; set; } = 25 * 1024 * 1024;
    public int ChunkSizeChars { get; set; } = 1200;
    public int ChunkOverlapChars { get; set; } = 200;
    public int MaxChunksPerDocument { get; set; } = 2000;
    public int EmbeddingConcurrency { get; set; } = 2;
    public int EmbeddingBatchSize { get; set; } = 16;
    public int MaxAttempts { get; set; } = 5;
    public int RetryDelaySeconds { get; set; } = 30;
    public int ProcessingLeaseSeconds { get; set; } = 900;
    public string[] AllowedExtensions { get; set; } = [".pdf", ".docx", ".txt", ".md"];
}

/// <summary>
/// PDF extraction settings. OCR is only used for pages that carry no text layer, so text PDFs
/// keep the fast PdfPig path.
/// </summary>
public sealed class PdfOptions
{
    public const string SectionName = "Pdf";
    /// <summary>Rasterize and OCR pages PdfPig returns no text for.</summary>
    public bool OcrFallback { get; set; } = true;
    /// <summary>Longest edge, in pixels, that the page is rasterized to before OCR.</summary>
    public int OcrMaxDimension { get; set; } = 2400;
    /// <summary>Total OCR budget per document, including time waiting for the OCR slot.</summary>
    public int OcrTimeoutSeconds { get; set; } = 180;
    /// <summary>Maximum number of pages OCR may process for one document.</summary>
    public int OcrMaxPages { get; set; } = 20;
    /// <summary>Per-page OCR timeout for the rasterizer and the text recognizer.</summary>
    public int OcrPageTimeoutSeconds { get; set; } = 30;
    public string OcrLanguage { get; set; } = "eng";
    public string PdfToPpmPath { get; set; } = "pdftoppm";
    public string TesseractPath { get; set; } = "tesseract";
}

public sealed class RetrievalOptions
{
    public const string SectionName = "Retrieval";
    public int DefaultLimit { get; set; } = 5;
    public int MaxLimit { get; set; } = 10;
    /// <summary>Combine dense vector and indexed full-text candidate rankings with RRF.</summary>
    public bool Hybrid { get; set; } = true;
    /// <summary>Apply a local BM25 rerank after the authoritative ACL recheck.</summary>
    public bool Rerank { get; set; } = true;
    public int CandidateMultiplier { get; set; } = 4;
    public int MaxCandidateChunks { get; set; } = 50;
    public int MaxKeywordCandidates { get; set; } = 150;
    public int RrfRankConstant { get; set; } = 60;
    public double RerankWeight { get; set; } = 1.5;
}

/// <summary>
/// Reranking provider. BM25 is local and deterministic; TEI calls a cross-encoder and falls back to
/// BM25 when the service is unavailable.
/// </summary>
public sealed class RerankingOptions
{
    public const string SectionName = "Reranking";
    public string Provider { get; set; } = "bm25";
    public string BaseUrl { get; set; } = "http://localhost:8098/";
    public string Model { get; set; } = "BAAI/bge-reranker-base";
    public int TimeoutSeconds { get; set; } = 10;
    public int MaxCandidates { get; set; } = 25;
}

public sealed class OpenCodeOptions
{
    public const string SectionName = "OpenCode";
    /// <summary>Optional executable override. Empty auto-resolves PATH, OPENCODE_CLI_PATH, or the npm install.</summary>
    public string Executable { get; set; } = "";
    public string? Model { get; set; }
    /// <summary>
    /// Deployment-configured allow-list of models an administrator may select in the UI. The
    /// default is the free hosted model. A user can never enter an arbitrary provider URL or model ID.
    /// </summary>
    public string[] AllowedModels { get; set; } = ["opencode/big-pickle"];
    public string Format { get; set; } = "json";
    public string LogLevel { get; set; } = "ERROR";
    public bool NoColor { get; set; } = true;
    /// <summary>Empty creates and cleans a per-request temporary working directory.</summary>
    public string WorkingDirectory { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 90;
    public int MaxConcurrency { get; set; } = 2;
    public int MaxOutputChars { get; set; } = 64 * 1024;
}

/// <summary>
/// Bounds for the agent loop. The loop stops at whichever budget is reached first, so a confused
/// model cannot spend an unbounded amount of time or tokens.
/// </summary>
public sealed class AgentOptions
{
    public const string SectionName = "Agent";
    public int MaxSteps { get; set; } = 8;
    public int TimeoutSeconds { get; set; } = 120;
    public int MaxObservationChars { get; set; } = 4000;
    public int MaxGoalChars { get; set; } = 2000;
    /// <summary>Provider calls allowed for one planning turn after a model failure. 1 disables retry.</summary>
    public int MaxModelCallAttempts { get; set; } = 2;
    /// <summary>Correction turns allowed after malformed model output before the run fails.</summary>
    public int MaxMalformedResponseRetries { get; set; } = 2;
    /// <summary>
    /// How long a privileged call stays actionable after it is requested. A decision made after this
    /// window is refused, and an approved call older than this is never executed. The check is
    /// repeated at execution time, not only when the decision is made, so an approval granted just
    /// before the deadline cannot execute just after it. 0 disables expiry; that is not recommended.
    /// </summary>
    public int ApprovalExpiryHours { get; set; } = 72;
    /// <summary>Optional allow-list. Empty means every registered tool is available.</summary>
    public string[] AllowedTools { get; set; } = [];
    /// <summary>
    /// How long a run may go without being saved before the recovery sweep fails it. Runs execute
    /// inline, so this must comfortably exceed the time budget plus one model or tool turn.
    /// </summary>
    public int RunLeaseSeconds { get; set; } = 300;
    /// <summary>How often the API checks for runs whose host disappeared mid-run.</summary>
    public int RecoveryIntervalSeconds { get; set; } = 30;
    /// <summary>
    /// Plan through Microsoft Agent Framework instead of calling the text model directly. The
    /// framework plans; the runner still validates every action and owns the approval gate.
    /// </summary>
    public bool UseAgentFramework { get; set; }
    /// <summary>
    /// Accept runs into a durable queue and execute them on a background worker instead of inside
    /// the creating request. Inline execution remains available for tests and small deployments.
    /// </summary>
    public bool QueueRuns { get; set; }
    public int QueuePollSeconds { get; set; } = 2;
    /// <summary>
    /// Deployment environment matched against <see cref="ApprovalRules"/>, for example
    /// <c>development</c>, <c>staging</c> or <c>production</c>. Server-side only.
    /// </summary>
    public string ApprovalEnvironment { get; set; } = "development";
    /// <summary>
    /// Optional rules for privileged tools. The first rule that matches the tool name and the
    /// current environment applies; when none matches, the default policy requires approval with
    /// only the tool's built-in bounds. Rules come from server configuration only.
    /// </summary>
    public ApprovalRuleOptions[] ApprovalRules { get; set; } = [];
}

/// <summary>
/// One server-side approval rule. <see cref="Action"/> is <c>require_approval</c> (default) or
/// <c>disable</c>. Scale limits apply only to <c>scale_deployment</c> and are stricter than the
/// integration's own bound.
/// </summary>
public sealed class ApprovalRuleOptions
{
    public string Tool { get; set; } = "";
    /// <summary>Environment name, or <c>*</c> to match every environment.</summary>
    public string Environment { get; set; } = "*";
    /// <summary><c>require_approval</c> (default) or <c>disable</c>.</summary>
    public string Action { get; set; } = "require_approval";
    public int? MaxReplicas { get; set; }
    public int? MaxScaleUpDelta { get; set; }
    public string[] AllowedDeployments { get; set; } = [];
}

/// <summary>
/// Optional outbound integrations. Everything is disabled by default so the demo runs offline;
/// enabling a provider is a configuration decision, not a code change.
/// </summary>
public sealed class IntegrationOptions
{
    public const string SectionName = "Integrations";
    public JiraOptions Jira { get; set; } = new();
    public TicketWebhookOptions TicketWebhook { get; set; } = new();
    public HealthProbeOptions Health { get; set; } = new();
    /// <summary>Read-only recent log lines used to enrich incident context.</summary>
    public LogsOptions Logs { get; set; } = new();
    /// <summary>External ticketing: read open tickets for context and create a ticket after approval.</summary>
    public TicketingOptions Ticketing { get; set; } = new();
    /// <summary>Read-only telemetry signals (metrics, alerts, events) used to enrich incident context.</summary>
    public TelemetryOptions Telemetry { get; set; } = new();
    /// <summary>Read-only Kubernetes deployment lookup plus one approved scale action.</summary>
    public KubernetesOptions Kubernetes { get; set; } = new();
    /// <summary>Generic read-only HTTP tools registered from configuration.</summary>
    public ExternalToolOptions[] ExternalTools { get; set; } = [];
}

public sealed class JiraOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    public string ProjectKey { get; set; } = "";
    public string UserEmail { get; set; } = "";
    public string ApiToken { get; set; } = "";
    public string IssueType { get; set; } = "Incident";
}

public sealed class TicketWebhookOptions
{
    public bool Enabled { get; set; }
    public string Url { get; set; } = "";
    public string? Token { get; set; }
}

public sealed class HealthProbeOptions
{
    public bool Enabled { get; set; }
    /// <summary>Base URL; the service name is appended as one escaped path segment.</summary>
    public string BaseUrl { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>
    /// Empty keeps the legacy <c>{BaseUrl}/{service}</c> probe. Set a path such as <c>/status</c> for
    /// the local sample service, which also reads <see cref="ReadyPath"/> and Kubernetes deployment state.
    /// </summary>
    public string StatusPath { get; set; } = "";
    public string ReadyPath { get; set; } = "";
    /// <summary>A live reading older than this is labelled stale. 0 disables the check.</summary>
    public int StaleAfterSeconds { get; set; } = 30;
}

public sealed class LogsOptions
{
    public bool Enabled { get; set; }
    /// <summary>Base URL; the service name is appended as one escaped path segment.</summary>
    public string BaseUrl { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>Most recent log lines read for one service.</summary>
    public int MaxLines { get; set; } = 30;
}

/// <summary>
/// Optional external ticketing adapter. When enabled it replaces the local ticket store for incident
/// context reads and ticket creation; an unavailable tracker is reported as unavailable instead of
/// falling back to local rows.
/// </summary>
public sealed class TicketingOptions
{
    public bool Enabled { get; set; }
    /// <summary>Base URL; <c>/tickets</c> is appended for reads and creates.</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Optional bearer token for the ticketing API.</summary>
    public string? Token { get; set; }
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>Most open tickets read for one service.</summary>
    public int MaxTickets { get; set; } = 10;
    /// <summary>
    /// Optional HTTP header the configured ticketing service supports for idempotent creates, for
    /// example <c>Idempotency-Key</c>. Empty means the service has no supported key, so an ambiguous
    /// create stays OutcomeUnknown and is never retried automatically.
    /// </summary>
    public string IdempotencyHeader { get; set; } = "";
}

/// <summary>
/// Optional read-only telemetry adapter. <c>{BaseUrl}/signals?service=...</c> returns metrics, alerts
/// or recent events for one service. When enabled, an unavailable source is reported as
/// unavailable and never replaced with invented signals.
/// </summary>
public sealed class TelemetryOptions
{
    public bool Enabled { get; set; }
    public string BaseUrl { get; set; } = "";
    /// <summary>Optional bearer token for the telemetry API.</summary>
    public string? Token { get; set; }
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>Most signals read for one service.</summary>
    public int MaxSignals { get; set; } = 10;
}

public sealed class KubernetesOptions
{
    public bool Enabled { get; set; }
    /// <summary>Kubernetes API base URL, for example <c>https://kubernetes.default.svc</c>.</summary>
    public string BaseUrl { get; set; } = "";
    /// <summary>Namespace the adapter reads deployments from and may scale.</summary>
    public string Namespace { get; set; } = "default";
    /// <summary>Optional bearer token for the Kubernetes API.</summary>
    public string? Token { get; set; }
    /// <summary>
    /// Optional base64-encoded PEM certificate authority for the Kubernetes API, for example the
    /// cluster CA from kubeconfig. When set, the API server certificate is trusted only through this
    /// CA and the hostname must still match; when empty, the system trust store is used.
    /// </summary>
    public string? CertificateAuthorityData { get; set; }
    public int TimeoutSeconds { get; set; } = 5;
    /// <summary>Upper bound the approved scale action may request.</summary>
    public int MaxReplicas { get; set; } = 10;
    /// <summary>Most deployments returned by the read-only lookup.</summary>
    public int MaxDeployments { get; set; } = 20;
}

public sealed class ExternalToolOptions
{
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>GET URL with <c>{parameter}</c> placeholders; values are URI-escaped.</summary>
    public string UrlTemplate { get; set; } = "";
    public string[] Parameters { get; set; } = [];
    public bool RequiresApproval { get; set; } = true;
    /// <summary>Hosts the template may call. Must name at least one host explicitly.</summary>
    public string[] AllowedHosts { get; set; } = [];
}

public sealed class StorageOptions
{
    public const string SectionName = "Storage";
    public string RootPath { get; set; } = "data/documents";
}

public sealed class QdrantOptions
{
    public const string SectionName = "Qdrant";
    public string BaseUrl { get; set; } = "http://localhost:6433/";
    public string CollectionName { get; set; } = "knowledge-chunks";
    public int VectorSize { get; set; } = 384;
    public string? ApiKey { get; set; }
}

public sealed class EmbeddingOptions
{
    public const string SectionName = "Embedding";
    public string BaseUrl { get; set; } = "http://localhost:8097/";
    public string ModelId { get; set; } = "BAAI/bge-small-en-v1.5";
    public int Dimensions { get; set; } = 384;
    public string QueryInstruction { get; set; } = "Represent this sentence for searching relevant passages: ";
}

public sealed class WorkerOptions
{
    public const string SectionName = "Worker";
    public int PollIntervalSeconds { get; set; } = 5;
    public int BatchSize { get; set; } = 2;
    public int OutboxBatchSize { get; set; } = 20;
    public int OutboxMaxAttempts { get; set; } = 10;
    public string MetricsUrl { get; set; } = "http://localhost:6225";
}

/// <summary>
/// Data-retention window for the audit trail. 0 disables purging; document storage is owned by
/// the document lifecycle and is never removed by this worker.
/// </summary>
public sealed class RetentionOptions
{
    public const string SectionName = "Retention";
    public int AuditDays { get; set; } = 365;
    /// <summary>Finished agent runs (with their steps and approvals) older than this are deleted. 0 disables.</summary>
    public int RunDays { get; set; } = 30;
    public int PurgeIntervalMinutes { get; set; } = 60;
}
