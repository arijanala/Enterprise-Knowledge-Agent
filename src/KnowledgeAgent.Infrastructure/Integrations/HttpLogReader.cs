using System.Text.Json;
using KnowledgeAgent.Application;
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
                IntegrationObservability.LogFailure(
                    logger, "logs", "read", IntegrationReasons.HttpError, (int)response.StatusCode);
                IntegrationObservability.Record("logs", "read", false, IntegrationReasons.HttpError);
                return null;
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("lines", out var lines) ||
                lines.ValueKind != JsonValueKind.Array)
            {
                IntegrationObservability.LogFailure(
                    logger, "logs", "read", IntegrationReasons.InvalidResponse);
                IntegrationObservability.Record("logs", "read", false, IntegrationReasons.InvalidResponse);
                return null;
            }

            var result = new List<string>();
            var truncated = false;
            foreach (var line in lines.EnumerateArray())
            {
                if (line.ValueKind != JsonValueKind.String) continue;
                var text = line.GetString();
                if (string.IsNullOrWhiteSpace(text)) continue;
                if (result.Count >= settings.MaxLines)
                {
                    truncated = true;
                    break;
                }
                result.Add(text.Trim());
            }

            if (truncated)
                IntegrationObservability.LogLimit(logger, "logs", "read", "MaxLines", settings.MaxLines);
            IntegrationObservability.Record(
                "logs", "read", true, truncated ? IntegrationReasons.LimitReached : IntegrationReasons.Ok);
            return result;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "logs", "read", reason);
            IntegrationObservability.Record("logs", "read", false, reason);
            return null;
        }
    }

}
