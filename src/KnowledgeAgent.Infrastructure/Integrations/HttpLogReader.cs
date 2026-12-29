using System.Diagnostics;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Reads recent log lines from an external log endpoint: <c>{BaseUrl}/{service}</c> returning
/// <c>{"lines":["..."]}</c> with the newest line first. The call is time-bounded and fail-closed:
/// any failure returns null so the caller reports that logs were not read instead of inventing them.
/// </summary>
public sealed class HttpLogReader(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    ILogger<HttpLogReader> logger) : ILogReader
{
    public bool Enabled => options.Value.Logs.Enabled;

    public async Task<IReadOnlyList<string>?> ReadRecentAsync(
        string tenantId, string service, CancellationToken ct)
    {
        var settings = options.Value.Logs;
        if (!Enabled) return null;

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            var url = $"{settings.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(service)}";
            using var response = await client.GetAsync(url, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Log read for {Service} failed with status {StatusCode}",
                    service, (int)response.StatusCode);
                Record(false);
                return null;
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("lines", out var lines) ||
                lines.ValueKind != JsonValueKind.Array)
            {
                Record(false);
                return null;
            }

            var result = new List<string>();
            foreach (var line in lines.EnumerateArray())
            {
                if (line.ValueKind != JsonValueKind.String) continue;
                var text = line.GetString();
                if (!string.IsNullOrWhiteSpace(text)) result.Add(text.Trim());
                if (result.Count >= settings.MaxLines) break;
            }

            Record(true);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            logger.LogWarning("Log read for {Service} failed: {ErrorType}", service, ex.GetType().Name);
            Record(false);
            return null;
        }
    }

    private static void Record(bool succeeded) =>
        AgentTelemetry.IntegrationCalls.Add(1, new TagList
        {
            { "provider", "logs" },
            { "operation", "read" },
            { "outcome", succeeded ? "succeeded" : "failed" }
        });
}
