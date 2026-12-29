using System.Globalization;
using System.Net.Http.Headers;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Read-only telemetry adapter. Reads <c>GET {BaseUrl}/signals?service={service}</c> returning
/// <c>{"signals":[{"kind":"metric","name":"http_5xx_rate","status":"firing","value":"4.1%",
/// "summary":"...","observedAt":"..."}]}</c>. The call is time-bounded, the list and each field are
/// capped, and any failure returns null so callers report telemetry as unavailable instead of
/// inventing signals.
/// </summary>
public sealed class HttpTelemetryReader(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    ILogger<HttpTelemetryReader> logger) : ITelemetryReader
{
    public bool Enabled => options.Value.Telemetry.Enabled;

    public async Task<IReadOnlyList<TelemetrySignal>?> ReadRecentAsync(
        string tenantId, string service, CancellationToken ct)
    {
        var settings = options.Value.Telemetry;
        if (!Enabled) return null;

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            var url = $"{settings.BaseUrl.TrimEnd('/')}/signals?service={Uri.EscapeDataString(service)}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (!string.IsNullOrWhiteSpace(settings.Token))
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.Token);

            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                IntegrationObservability.LogFailure(
                    logger, "telemetry", "read", IntegrationReasons.HttpError, (int)response.StatusCode);
                IntegrationObservability.Record("telemetry", "read", false, IntegrationReasons.HttpError);
                return null;
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("signals", out var signals) ||
                signals.ValueKind != JsonValueKind.Array)
            {
                IntegrationObservability.LogFailure(
                    logger, "telemetry", "read", IntegrationReasons.InvalidResponse);
                IntegrationObservability.Record("telemetry", "read", false, IntegrationReasons.InvalidResponse);
                return null;
            }

            var results = new List<TelemetrySignal>();
            var truncated = false;
            foreach (var item in signals.EnumerateArray())
            {
                if (results.Count >= settings.MaxSignals)
                {
                    truncated = true;
                    break;
                }
                if (item.ValueKind != JsonValueKind.Object) continue;
                var name = ReadString(item, "name");
                var status = ReadString(item, "status");
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(status)) continue;

                results.Add(new TelemetrySignal(
                    Truncate(ReadString(item, "kind") ?? "signal", 20),
                    Truncate(name, 80),
                    Truncate(status, 40),
                    TruncateOrNull(ReadString(item, "value"), 40),
                    TruncateOrNull(ReadString(item, "summary"), 160),
                    ParseDate(ReadString(item, "observedAt"))));
            }

            if (truncated)
                IntegrationObservability.LogLimit(logger, "telemetry", "read", "MaxSignals", settings.MaxSignals);
            IntegrationObservability.Record(
                "telemetry", "read", true, truncated ? IntegrationReasons.LimitReached : IntegrationReasons.Ok);
            return results;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "telemetry", "read", reason);
            IntegrationObservability.Record("telemetry", "read", false, reason);
            return null;
        }
    }

    private static string? ReadString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private static string? TruncateOrNull(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : Truncate(value.Trim(), max);

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

}
