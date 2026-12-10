using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Reads live status from an external health endpoint: <c>{BaseUrl}/{service}</c> returning
/// <c>{"status":"...","summary":"..."}</c>. Any failure returns null so the caller can fall back to
/// the catalog instead of reporting an invented status.
/// </summary>
public sealed class HttpServiceHealthProbe(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    TimeProvider clock,
    ILogger<HttpServiceHealthProbe> logger) : IServiceHealthProbe
{
    public bool Enabled => options.Value.Health.Enabled;

    public async Task<ServiceHealth?> ProbeAsync(string tenantId, string service, CancellationToken ct)
    {
        var settings = options.Value.Health;
        if (!Enabled) return null;

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            var url = $"{settings.BaseUrl.TrimEnd('/')}/{Uri.EscapeDataString(service)}";
            using var response = await client.GetAsync(url, timeout.Token);
            if (!response.IsSuccessStatusCode) return null;

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var root = document.RootElement;
            if (!root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                return null;

            var summary = root.TryGetProperty("summary", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
            return new ServiceHealth(tenantId, service, status.GetString() ?? "unknown",
                summary, clock.GetUtcNow());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            logger.LogDebug("Health probe for {Service} unavailable: {ErrorType}", service, ex.GetType().Name);
            return null;
        }
    }
}
