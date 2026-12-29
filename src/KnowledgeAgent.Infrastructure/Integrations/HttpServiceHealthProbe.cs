using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Reads live status from an external health endpoint: <c>{BaseUrl}/{service}</c> returning
/// <c>{"status":"...","summary":"...","dependencies":[{"name":"db","status":"healthy"}]}</c>.
/// Dependencies are optional. Any failure returns null so the caller can fall back to the catalog
/// instead of reporting an invented status.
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
            if (!response.IsSuccessStatusCode)
            {
                IntegrationObservability.LogFailure(
                    logger, "health", "probe", IntegrationReasons.HttpError, (int)response.StatusCode);
                IntegrationObservability.Record("health", "probe", false, IntegrationReasons.HttpError);
                return null;
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
            {
                IntegrationObservability.LogFailure(
                    logger, "health", "probe", IntegrationReasons.InvalidResponse);
                IntegrationObservability.Record("health", "probe", false, IntegrationReasons.InvalidResponse);
                return null;
            }

            var summary = root.TryGetProperty("summary", out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? ""
                : "";
            IntegrationObservability.Record("health", "probe", true, IntegrationReasons.Ok);
            return new ServiceHealth(tenantId, service, status.GetString() ?? "unknown",
                summary, clock.GetUtcNow(), Dependencies: ReadDependencies(root));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "health", "probe", reason);
            IntegrationObservability.Record("health", "probe", false, reason);
            return null;
        }
    }

    private static IReadOnlyList<ServiceDependency>? ReadDependencies(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("dependencies", out var dependencies) ||
            dependencies.ValueKind != JsonValueKind.Array)
            return null;

        var list = new List<ServiceDependency>();
        foreach (var item in dependencies.EnumerateArray())
        {
            if (list.Count >= 10) break;
            if (item.ValueKind != JsonValueKind.Object ||
                !item.TryGetProperty("name", out var name) || name.ValueKind != JsonValueKind.String ||
                !item.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.String)
                continue;
            var summary = item.TryGetProperty("summary", out var summaryElement) &&
                          summaryElement.ValueKind == JsonValueKind.String
                ? summaryElement.GetString()
                : null;
            list.Add(new ServiceDependency(
                Truncate(name.GetString() ?? "unknown", 80),
                Truncate(status.GetString() ?? "unknown", 40),
                string.IsNullOrWhiteSpace(summary) ? null : Truncate(summary, 160)));
        }
        return list.Count == 0 ? null : list;
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";
}
