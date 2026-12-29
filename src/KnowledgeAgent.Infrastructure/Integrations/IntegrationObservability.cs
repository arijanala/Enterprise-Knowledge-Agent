using System.Diagnostics;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>Low-cardinality reasons for outbound integration results. No payloads or arguments.</summary>
public static class IntegrationReasons
{
    public const string Ok = "ok";
    public const string HttpError = "http_error";
    public const string Timeout = "timeout";
    public const string Unavailable = "unavailable";
    public const string InvalidResponse = "invalid_response";
    public const string ResponseTooLarge = "response_too_large";
    public const string LimitReached = "limit_reached";
    public const string Redirect = "redirect";
    public const string Error = "error";
}

/// <summary>
/// Shared logging and metrics for optional integrations. Records only provider, operation, outcome,
/// reason and status code; never URLs, tokens, response bodies, tool arguments or goals.
/// </summary>
public static class IntegrationObservability
{
    public static string Classify(Exception exception) => exception switch
    {
        ResponseTooLargeException => IntegrationReasons.ResponseTooLarge,
        JsonException => IntegrationReasons.InvalidResponse,
        TaskCanceledException or TimeoutException => IntegrationReasons.Timeout,
        HttpRequestException => IntegrationReasons.Unavailable,
        _ => IntegrationReasons.Error
    };

    public static void Record(string provider, string operation, bool succeeded, string reason) =>
        AgentTelemetry.IntegrationCalls.Add(1, new TagList
        {
            { "provider", provider },
            { "operation", operation },
            { "outcome", succeeded ? "succeeded" : "failed" },
            { "reason", reason }
        });

    public static void LogFailure(
        ILogger logger, string provider, string operation, string reason, int? statusCode = null)
    {
        if (statusCode is not null)
            logger.LogWarning(
                "Integration {Provider} {Operation} failed: {Reason} (status {StatusCode})",
                provider, operation, reason, statusCode.Value);
        else
            logger.LogWarning("Integration {Provider} {Operation} failed: {Reason}", provider, operation, reason);
    }

    public static void LogLimit(
        ILogger logger, string provider, string operation, string limitName, int limit) =>
        logger.LogWarning(
            "Integration {Provider} {Operation} reached configured limit {LimitName}={Limit}; results were truncated",
            provider, operation, limitName, limit);

    /// <summary>
    /// Logs which optional integrations are enabled or disabled and publishes the same state as the
    /// <c>agent.integration.enabled</c> gauge. Disabled is different from enabled-but-unavailable.
    /// </summary>
    public static void ReportConfiguration(ILogger logger, IntegrationOptions options)
    {
        AgentTelemetry.Integrations.Set("jira", options.Jira.Enabled);
        AgentTelemetry.Integrations.Set("webhook", options.TicketWebhook.Enabled);
        AgentTelemetry.Integrations.Set("health", options.Health.Enabled);
        AgentTelemetry.Integrations.Set("logs", options.Logs.Enabled);
        AgentTelemetry.Integrations.Set("ticketing", options.Ticketing.Enabled);
        AgentTelemetry.Integrations.Set("telemetry", options.Telemetry.Enabled);
        AgentTelemetry.Integrations.Set("kubernetes", options.Kubernetes.Enabled);
        AgentTelemetry.Integrations.Set("external_tools", options.ExternalTools.Length > 0);

        logger.LogInformation(
            "Optional integrations: Jira={Jira}, TicketWebhook={TicketWebhook}, Health={Health}, Logs={Logs}, " +
            "Ticketing={Ticketing}, Telemetry={Telemetry}, Kubernetes={Kubernetes}, ExternalTools={ExternalTools}",
            options.Jira.Enabled, options.TicketWebhook.Enabled, options.Health.Enabled, options.Logs.Enabled,
            options.Ticketing.Enabled, options.Telemetry.Enabled, options.Kubernetes.Enabled,
            options.ExternalTools.Length > 0);
    }
}
