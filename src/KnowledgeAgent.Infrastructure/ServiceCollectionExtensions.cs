using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Application.Prompts;
using KnowledgeAgent.Application.Runbooks;
using KnowledgeAgent.Infrastructure.Integrations;
using KnowledgeAgent.Infrastructure.Tools;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddKnowledgeInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<IngestionOptions>().Bind(configuration.GetSection(IngestionOptions.SectionName))
            .Validate(o => o.MaxFileBytes > 0 && o.ChunkSizeChars >= 200 && o.ChunkOverlapChars >= 0 && o.ChunkOverlapChars < o.ChunkSizeChars,
                "Ingestion chunk and file limits are invalid.")
            .ValidateOnStart();
        services.AddOptions<RetrievalOptions>().Bind(configuration.GetSection(RetrievalOptions.SectionName))
            .Validate(o => o.DefaultLimit > 0 && o.MaxLimit >= o.DefaultLimit &&
                           o.CandidateMultiplier is >= 1 and <= 10 && o.MaxCandidateChunks >= o.MaxLimit &&
                           o.MaxKeywordCandidates is >= 20 and <= 5000 && o.RrfRankConstant > 0 &&
                           o.RerankWeight is >= 0.1 and <= 5,
                "Retrieval limits, candidate pool or fusion settings are invalid.")
            .ValidateOnStart();
        services.AddOptions<RerankingOptions>().Bind(configuration.GetSection(RerankingOptions.SectionName))
            .Validate(o => o.Provider is "bm25" or "tei",
                "Reranking provider must be 'bm25' or 'tei'.")
            .Validate(o => o.Provider != "tei" ||
                           (Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _) &&
                            !string.IsNullOrWhiteSpace(o.Model) &&
                            o.TimeoutSeconds is >= 1 and <= 60 &&
                            o.MaxCandidates is >= 1 and <= 100),
                "The TEI reranker needs an absolute base URL, a model, a valid timeout and a candidate limit.")
            .ValidateOnStart();
        services.AddOptions<PdfOptions>().Bind(configuration.GetSection(PdfOptions.SectionName))
            .Validate(o => o.OcrMaxDimension is >= 600 and <= 5000 &&
                           o.OcrTimeoutSeconds is >= 1 and <= 600 &&
                           o.OcrMaxPages is >= 1 and <= 500 &&
                           o.OcrPageTimeoutSeconds is >= 1 and <= 600 &&
                           IsValidOcrLanguage(o.OcrLanguage) &&
                           !string.IsNullOrWhiteSpace(o.PdfToPpmPath) &&
                           !string.IsNullOrWhiteSpace(o.TesseractPath),
                "PDF OCR settings are invalid.")
            .ValidateOnStart();
        services.AddOptions<OpenCodeOptions>().Bind(configuration.GetSection(OpenCodeOptions.SectionName))
            .Validate(o => o.TimeoutSeconds is >= 5 and <= 600 && o.MaxConcurrency is >= 1 and <= 16 && o.MaxOutputChars > 0 && (o.Format.Equals("json", StringComparison.OrdinalIgnoreCase) || o.Format.Equals("text", StringComparison.OrdinalIgnoreCase)),
                "OpenCode timeout, concurrency, output limit or format is invalid.")
            .Validate(o => o.AllowedModels.Length is > 0 and <= 16 &&
                           o.AllowedModels.All(model => !string.IsNullOrWhiteSpace(model) &&
                               model.Length <= 128 &&
                               System.Text.RegularExpressions.Regex.IsMatch(model, @"^[A-Za-z0-9._-]+/[A-Za-z0-9._:-]+$")),
                "OpenCode AllowedModels must contain one to sixteen provider/model identifiers; URLs and arbitrary model IDs are not allowed.")
            .Validate(o => string.IsNullOrWhiteSpace(o.Model) ||
                           o.AllowedModels.Length == 0 ||
                           o.AllowedModels.Contains(o.Model.Trim(), StringComparer.OrdinalIgnoreCase),
                "OpenCode Model must be one of the deployment-configured OpenCode AllowedModels.")
            .ValidateOnStart();
        services.AddOptions<StorageOptions>().Bind(configuration.GetSection(StorageOptions.SectionName));
        services.AddOptions<QdrantOptions>().Bind(configuration.GetSection(QdrantOptions.SectionName))
            .Validate(o => o.VectorSize > 0 && !string.IsNullOrWhiteSpace(o.CollectionName), "Qdrant configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<EmbeddingOptions>().Bind(configuration.GetSection(EmbeddingOptions.SectionName))
            .Validate(o => o.Dimensions > 0 && !string.IsNullOrWhiteSpace(o.ModelId), "Embedding configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<WorkerOptions>().Bind(configuration.GetSection(WorkerOptions.SectionName));
        services.AddOptions<AgentOptions>().Bind(configuration.GetSection(AgentOptions.SectionName))
            .Validate(o => o.MaxSteps is >= 1 and <= 20 &&
                           o.TimeoutSeconds is >= 5 and <= 600 &&
                           o.MaxObservationChars is >= 200 and <= 20_000 &&
                           o.MaxGoalChars is >= 100 and <= 10_000 &&
                           o.MaxModelCallAttempts is >= 1 and <= 3 &&
                           o.MaxMalformedResponseRetries is >= 0 and <= 4 &&
                           o.AllowedTools.Length <= 32 &&
                           o.RunLeaseSeconds > o.TimeoutSeconds && o.RunLeaseSeconds <= 86_400 &&
                           o.ApprovalExpiryHours is >= 0 and <= 8_760 &&
                           o.RecoveryIntervalSeconds is >= 5 and <= 3_600 &&
                           o.QueuePollSeconds is >= 1 and <= 30 &&
                           ApprovalRules.Validate(o,
                               configuration.GetSection(IntegrationOptions.SectionName).Get<IntegrationOptions>() ?? new IntegrationOptions()).Length == 0,
                "Agent step, time or size budgets are invalid; the run lease must exceed the run timeout, or approval policy configuration is invalid.")
            .ValidateOnStart();
        services.AddOptions<PromptOptions>().Bind(configuration.GetSection(PromptOptions.SectionName));
        services.AddSingleton<IPromptRegistry, PromptRegistry>();
        services.AddOptions<IntegrationOptions>().Bind(configuration.GetSection(IntegrationOptions.SectionName))
            .Validate(o => !o.Jira.Enabled ||
                           (Uri.TryCreate(o.Jira.BaseUrl, UriKind.Absolute, out _) &&
                            !string.IsNullOrWhiteSpace(o.Jira.ProjectKey) &&
                            !string.IsNullOrWhiteSpace(o.Jira.UserEmail) &&
                            !string.IsNullOrWhiteSpace(o.Jira.ApiToken)),
                "Jira is enabled but its base URL, project key, user email or API token is missing.")
            .Validate(o => !o.TicketWebhook.Enabled || Uri.TryCreate(o.TicketWebhook.Url, UriKind.Absolute, out _),
                "The ticket webhook is enabled without an absolute URL.")
            .Validate(o => !o.Health.Enabled ||
                           (Uri.TryCreate(o.Health.BaseUrl, UriKind.Absolute, out _) &&
                            o.Health.TimeoutSeconds is >= 1 and <= 30 &&
                            o.Health.StaleAfterSeconds is >= 0 and <= 86_400 &&
                            IsOptionalPath(o.Health.StatusPath) && IsOptionalPath(o.Health.ReadyPath)),
                "The health probe is enabled without an absolute base URL, a valid timeout, a valid freshness window or a valid status path.")
            .Validate(o => !o.Logs.Enabled ||
                           (Uri.TryCreate(o.Logs.BaseUrl, UriKind.Absolute, out _) &&
                            o.Logs.TimeoutSeconds is >= 1 and <= 30 &&
                            o.Logs.MaxLines is >= 1 and <= 200),
                "The log reader is enabled without an absolute base URL, a valid timeout or a line limit.")
            .Validate(o => !o.Ticketing.Enabled ||
                           (Uri.TryCreate(o.Ticketing.BaseUrl, UriKind.Absolute, out _) &&
                            o.Ticketing.TimeoutSeconds is >= 1 and <= 30 &&
                            o.Ticketing.MaxTickets is >= 1 and <= 50 &&
                            (string.IsNullOrEmpty(o.Ticketing.IdempotencyHeader) ||
                             (o.Ticketing.IdempotencyHeader.Length <= 64 &&
                              o.Ticketing.IdempotencyHeader.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))),
                "The ticketing integration is enabled without an absolute base URL, a valid timeout, a ticket limit or a valid idempotency header.")
            .Validate(o => !o.Telemetry.Enabled ||
                           (Uri.TryCreate(o.Telemetry.BaseUrl, UriKind.Absolute, out _) &&
                            o.Telemetry.TimeoutSeconds is >= 1 and <= 30 &&
                            o.Telemetry.MaxSignals is >= 1 and <= 50),
                "The telemetry integration is enabled without an absolute base URL, a valid timeout or a signal limit.")
            .Validate(o => !o.Kubernetes.Enabled ||
                           (Uri.TryCreate(o.Kubernetes.BaseUrl, UriKind.Absolute, out _) &&
                            !string.IsNullOrWhiteSpace(o.Kubernetes.Namespace) &&
                            o.Kubernetes.Namespace.Length <= 63 &&
                            o.Kubernetes.Namespace.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-') &&
                            o.Kubernetes.TimeoutSeconds is >= 1 and <= 30 &&
                            o.Kubernetes.MaxReplicas is >= 1 and <= 100 &&
                            o.Kubernetes.MaxDeployments is >= 1 and <= 200 &&
                            KubernetesCertificateTrust.IsValid(o.Kubernetes.CertificateAuthorityData)),
                "The Kubernetes integration is enabled without an absolute base URL, a valid namespace, timeout, replica bound, deployment limit or certificate authority.")
            .Validate(o => o.ExternalTools.Select(tool => tool.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() ==
                           o.ExternalTools.Length,
                "External tool names must be unique.")
            .Validate(o => o.ExternalTools.All(tool =>
                    !string.IsNullOrWhiteSpace(tool.Name) &&
                    tool.Name.Length <= 64 &&
                    tool.Name.All(c => char.IsLetterOrDigit(c) || c is '_' or '-') &&
                    !string.IsNullOrWhiteSpace(tool.Description) &&
                    Uri.TryCreate(tool.UrlTemplate.Replace("{", "").Replace("}", ""), UriKind.Absolute, out _) &&
                    tool.AllowedHosts.Length > 0 &&
                    tool.AllowedHosts.All(host => !string.IsNullOrWhiteSpace(host) &&
                                                  !host.Contains('/') && !host.Contains(':'))),
                "An external tool needs a simple name, a description, an absolute URL template and at least one allowed host.")
            .ValidateOnStart();
        services.AddOptions<RetentionOptions>().Bind(configuration.GetSection(RetentionOptions.SectionName))
            .Validate(o => o.AuditDays is >= 0 and <= 3650 &&
                           o.RunDays is >= 0 and <= 3650 &&
                           o.PurgeIntervalMinutes is >= 5 and <= 1440,
                "Audit or run retention window, or purge interval, is invalid.")
            .ValidateOnStart();

        var connection = configuration.GetConnectionString("Knowledge")
                         ?? "Host=localhost;Database=knowledge;Username=knowledge;Password=local-development-only";
        services.AddDbContext<KnowledgeDbContext>(o => o.UseNpgsql(connection));

        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IDocumentRepository, PostgresDocumentRepository>();
        services.AddScoped<IOutboxStore, PostgresOutboxStore>();
        services.AddScoped<OutboxDispatcher>();
        services.AddScoped<IAuditLog, PostgresAuditLog>();

        services.AddSingleton<LocalFileDocumentStorage>();
        services.AddSingleton<IDocumentStorage>(sp => sp.GetRequiredService<LocalFileDocumentStorage>());
        services.AddSingleton<IDocumentTextExtractor, DocumentTextExtractor>();
        services.AddSingleton<ITextChunker, TextChunker>();
        services.AddSingleton<Bm25ChunkReranker>();
        var reranking = configuration.GetSection(RerankingOptions.SectionName).Get<RerankingOptions>();
        if (reranking?.Provider == "tei")
        {
            services.AddHttpClient(TeiCrossEncoderReranker.HttpClientName, client =>
                client.Timeout = TimeSpan.FromSeconds(reranking.TimeoutSeconds));
            services.AddSingleton<IChunkReranker>(provider => new TeiCrossEncoderReranker(
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<Bm25ChunkReranker>(),
                provider.GetRequiredService<IOptions<RerankingOptions>>(),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<TeiCrossEncoderReranker>>()));
        }
        else
        {
            services.AddSingleton<IChunkReranker>(provider => provider.GetRequiredService<Bm25ChunkReranker>());
        }
        services.AddHostedService<StorageInitializer>();

        services.AddHttpClient<IEmbeddingClient, BgeEmbeddingClient>((sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<EmbeddingOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
        }).AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(250);
            options.Retry.UseJitter = true;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(15);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(45);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.MinimumThroughput = 5;
            options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        });

        services.AddHttpClient("qdrant", (sp, client) =>
        {
            var options = sp.GetRequiredService<IOptions<QdrantOptions>>().Value;
            client.BaseAddress = new Uri(options.BaseUrl);
            if (!string.IsNullOrWhiteSpace(options.ApiKey)) client.DefaultRequestHeaders.Add("api-key", options.ApiKey);
        }).AddStandardResilienceHandler(options =>
        {
            options.Retry.MaxRetryAttempts = 2;
            options.Retry.Delay = TimeSpan.FromMilliseconds(200);
            options.Retry.UseJitter = true;
            options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(10);
            options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
            options.CircuitBreaker.MinimumThroughput = 5;
            options.CircuitBreaker.BreakDuration = TimeSpan.FromSeconds(15);
        });
        // Outbound integrations run without the retrying handler on purpose: a retried POST would
        // duplicate a ticket. Failures are reported to the caller instead. Automatic redirects are
        // disabled for every adapter, so a 3xx cannot bounce a request to loopback, a private
        // address or cloud metadata; the adapter treats the 3xx as a failed call.
        services.AddHttpClient(JiraTicketPublisher.HttpClientName, client =>
                client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });
        // Configured external tools never follow redirects, so a 3xx cannot bypass the host
        // allow-list and reach loopback, private or cloud metadata addresses.
        services.AddHttpClient(ConfigurableHttpTool.HttpClientName, client =>
                client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false
            });
        // Kubernetes API calls never follow redirects. A local cluster's self-signed API certificate
        // can be verified through an explicitly configured cluster CA instead of disabling checks.
        services.AddHttpClient(KubernetesWorkloadClient.HttpClientName, client =>
                client.Timeout = TimeSpan.FromSeconds(15))
            .ConfigurePrimaryHttpMessageHandler(sp =>
            {
                var handler = new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    UseCookies = false
                };
                var certificateAuthority = sp.GetRequiredService<IOptions<IntegrationOptions>>()
                    .Value.Kubernetes.CertificateAuthorityData;
                KubernetesCertificateTrust.Configure(handler, certificateAuthority);
                return handler;
            });
        services.AddScoped<ITicketPublisher, JiraTicketPublisher>();
        services.AddScoped<ITicketPublisher, WebhookTicketPublisher>();
        services.AddScoped<IServiceHealthProbe, HttpServiceHealthProbe>();
        services.AddScoped<ILogReader, HttpLogReader>();
        services.AddScoped<HttpTicketClient>();
        services.AddScoped<ITicketReader>(sp => sp.GetRequiredService<HttpTicketClient>());
        services.AddScoped<ITicketCreator>(sp => sp.GetRequiredService<HttpTicketClient>());
        services.AddScoped<ITelemetryReader, HttpTelemetryReader>();
        services.AddScoped<KubernetesWorkloadClient>();
        services.AddScoped<IDeploymentReader>(sp => sp.GetRequiredService<KubernetesWorkloadClient>());
        services.AddScoped<IDeploymentScaler>(sp => sp.GetRequiredService<KubernetesWorkloadClient>());

        var integrationOptions = configuration.GetSection(IntegrationOptions.SectionName).Get<IntegrationOptions>();
        foreach (var externalTool in integrationOptions?.ExternalTools ?? [])
        {
            var tool = externalTool;
            services.AddScoped<IAgentTool>(provider => new ConfigurableHttpTool(
                tool,
                provider.GetRequiredService<IHttpClientFactory>(),
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<ConfigurableHttpTool>>()));
        }

        services.AddSingleton<OpenCodeHealthCheckCache>();
        services.AddSingleton<QdrantCollectionState>();
        services.AddScoped(sp => new QdrantVectorStore(
            sp.GetRequiredService<IHttpClientFactory>().CreateClient("qdrant"),
            sp.GetRequiredService<IEmbeddingClient>(),
            sp.GetRequiredService<IOptions<QdrantOptions>>(),
            sp.GetRequiredService<IOptions<RetrievalOptions>>(),
            sp.GetRequiredService<Microsoft.Extensions.Logging.ILogger<QdrantVectorStore>>(),
            sp.GetRequiredService<QdrantCollectionState>()));
        services.AddScoped<IVectorSearch>(sp => sp.GetRequiredService<QdrantVectorStore>());
        services.AddScoped<IVectorAclWriter>(sp => sp.GetRequiredService<QdrantVectorStore>());
        services.AddScoped<IVectorIndexWriter>(sp => sp.GetRequiredService<QdrantVectorStore>());

        services.AddScoped<IModelSettingsStore, PostgresModelSettingsStore>();
        services.AddScoped<IModelSelectionService, ModelSelectionService>();
        services.AddSingleton<IModelCliProbe, OpenCodeCliProbe>();
        services.AddSingleton<OpenCodeCliClient>();
        services.AddSingleton<ILlmClient>(sp => sp.GetRequiredService<OpenCodeCliClient>());
        services.AddSingleton<IModelConnectionTester>(sp => sp.GetRequiredService<OpenCodeCliClient>());
        services.AddScoped<ModelSettingsService>();
        services.AddScoped<IPlaybookStore, PostgresPlaybookStore>();
        services.AddScoped<PlaybookValidator>();
        services.AddScoped<PlaybookService>();
        services.AddHostedService<VectorStoreInitializer>();
        services.AddScoped<IRunbookSearch, RunbookSearch>();
        services.AddScoped<DocumentUploadService>();
        services.AddScoped<DocumentAdminService>();
        services.AddScoped<DocumentIngestionHandler>();

        services.AddScoped<IAgentRunStore, PostgresAgentRunStore>();
        services.AddScoped<IServiceHealthStore, PostgresServiceHealthStore>();
        services.AddScoped<IIncidentTicketStore, PostgresIncidentTicketStore>();
        services.AddScoped<IApprovalPolicyEvaluator, ApprovalPolicyEvaluator>();

        services.AddScoped<IAgentTool, SearchRunbooksTool>();
        services.AddScoped<IAgentTool, GetServiceHealthTool>();
        services.AddScoped<IAgentTool, GetOpenIncidentsTool>();
        services.AddScoped<IAgentTool, CreateIncidentTicketTool>();
        services.AddScoped<IAgentTool, RestartServiceTool>();
        services.AddScoped<IAgentTool, GetIncidentContextTool>();
        // Kubernetes tools exist only when the adapter is configured, so the default offline demo
        // keeps its original six tools. The read path is read-only; the scale path is gated.
        if (integrationOptions?.Kubernetes?.Enabled == true)
        {
            services.AddScoped<IAgentTool, GetRecentDeploymentsTool>();
            services.AddScoped<IAgentTool, ScaleDeploymentTool>();
        }
        services.AddScoped<IToolRegistry, ToolRegistry>();
        services.AddSingleton<OpenCodeAgentModel>();
        services.AddSingleton<IAgentModel>(provider =>
        {
            var textModel = provider.GetRequiredService<OpenCodeAgentModel>();
            if (!provider.GetRequiredService<IOptions<AgentOptions>>().Value.UseAgentFramework) return textModel;
            return new Infrastructure.AgentFramework.AgentFrameworkPlanner(
                textModel,
                provider.GetRequiredService<Microsoft.Extensions.Logging.ILogger<Infrastructure.AgentFramework.AgentFrameworkPlanner>>());
        });
        services.AddScoped<IAgentRunner, AgentRunner>();
        services.AddScoped<IAgentRunRecovery, AgentRunRecovery>();
        services.AddScoped<IAgentRunQueue, AgentRunQueue>();

        return services;
    }

    private static bool IsOptionalPath(string? value) =>
        string.IsNullOrWhiteSpace(value) ||
        (value.StartsWith('/') && value.Length <= 256 && !value.Contains("://") && !value.Contains(".."));

    /// <summary>Tesseract language names are short tokens such as <c>eng</c> or <c>deu+eng</c>.</summary>
    private static bool IsValidOcrLanguage(string? value) =>
        value is { Length: > 0 and <= 32 } && value.All(c => char.IsLetterOrDigit(c) || c is '_' or '+' or '-');
}
