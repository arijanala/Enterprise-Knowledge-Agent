using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Reads live status from an external health endpoint. With no <c>StatusPath</c> it keeps the legacy
/// <c>{BaseUrl}/{service}</c> contract and returns null on failure so the caller can show the catalog
/// fallback. With <c>StatusPath</c> set (the local sample service) it reads <c>/status</c>, optionally
/// <c>/readyz</c>, and combines the answer with Kubernetes deployment state. In that mode an
/// unreachable or malformed live source is returned as an explicit <c>unavailable</c> reading instead
/// of silently becoming catalog data.
/// </summary>
public sealed class HttpServiceHealthProbe(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    TimeProvider clock,
    ILogger<HttpServiceHealthProbe> logger,
    IDeploymentReader? deployments = null) : IServiceHealthProbe
{
    private const string SampleSource = "live sample service (/status, /readyz; Kubernetes deployment API)";
    private const string GenericLiveSource = "live health endpoint";

    public bool Enabled => options.Value.Health.Enabled;

    public async Task<ServiceHealth?> ProbeAsync(string tenantId, string service, CancellationToken ct)
    {
        var settings = options.Value.Health;
        if (!Enabled) return null;

        if (!string.IsNullOrWhiteSpace(settings.StatusPath))
            return await ProbeSampleServiceAsync(tenantId, service, settings, ct);

        return await ProbeLegacyAsync(tenantId, service, settings, ct);
    }

    private async Task<ServiceHealth?> ProbeLegacyAsync(
        string tenantId, string service, HealthProbeOptions settings, CancellationToken ct)
    {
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
                summary, clock.GetUtcNow(), Dependencies: ReadDependencies(root),
                Source: GenericLiveSource);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "health", "probe", reason);
            IntegrationObservability.Record("health", "probe", false, reason);
            return null;
        }
    }

    private async Task<ServiceHealth> ProbeSampleServiceAsync(
        string tenantId, string service, HealthProbeOptions settings, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        var dependencies = new List<ServiceDependency>();
        var deployment = await ReadDeploymentAsync(tenantId, service, dependencies, timeout.Token);
        var deploymentNote = string.Empty;
        if (deployment is not null && (deployment.Status != "Available" ||
                                       deployment.ReadyReplicas < deployment.DesiredReplicas))
        {
            deploymentNote = $" Deployment {deployment.Name} is {deployment.Status} " +
                             $"({deployment.ReadyReplicas}/{deployment.DesiredReplicas} ready); recovery is not confirmed.";
        }

        try
        {
            var statusUrl = BuildPathUrl(settings.BaseUrl, settings.StatusPath);
            using var response = await client.GetAsync(statusUrl, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                IntegrationObservability.LogFailure(
                    logger, "health", "probe", IntegrationReasons.HttpError, (int)response.StatusCode);
                IntegrationObservability.Record("health", "probe", false, IntegrationReasons.HttpError);
                return Unavailable(tenantId, service, now,
                    $"Live sample service /status returned {(int)response.StatusCode}; live health is unavailable.",
                    dependencies);
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("status", out var statusElement) ||
                statusElement.ValueKind != JsonValueKind.String ||
                string.IsNullOrWhiteSpace(statusElement.GetString()))
            {
                IntegrationObservability.LogFailure(
                    logger, "health", "probe", IntegrationReasons.InvalidResponse);
                IntegrationObservability.Record("health", "probe", false, IntegrationReasons.InvalidResponse);
                return Unavailable(tenantId, service, now,
                    "Live sample service returned an invalid /status response; live health is unavailable.",
                    dependencies);
            }

            if (root.TryGetProperty("service", out var serviceElement) &&
                serviceElement.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(serviceElement.GetString()) &&
                !string.Equals(serviceElement.GetString(), service, StringComparison.OrdinalIgnoreCase))
            {
                IntegrationObservability.Record("health", "probe", false, IntegrationReasons.InvalidResponse);
                return Unavailable(tenantId, service, now,
                    $"Live sample service answered for '{serviceElement.GetString()}', not '{service}'.",
                    dependencies);
            }

            var status = statusElement.GetString()!.Trim().ToLowerInvariant();
            var baseStatus = status;
            var summary = root.TryGetProperty("summary", out var summaryElement) &&
                          summaryElement.ValueKind == JsonValueKind.String &&
                          !string.IsNullOrWhiteSpace(summaryElement.GetString())
                ? summaryElement.GetString()!.Trim()
                : $"Live sample service reports {status}.";
            var version = ReadString(root, "version");
            var replica = ReadString(root, "replica");
            if (version is not null) summary += $" Version {version}.";
            if (replica is not null) summary += $" Replica {replica}.";
            if (!string.IsNullOrWhiteSpace(deploymentNote)) summary += deploymentNote;

            var observedAt = ReadObservedAt(root) ?? now;
            var stale = settings.StaleAfterSeconds > 0 &&
                        now - observedAt > TimeSpan.FromSeconds(settings.StaleAfterSeconds);

            var readiness = await ReadReadinessAsync(settings, dependencies, timeout.Token);
            if (!readiness.Ready)
            {
                status = "unavailable";
                summary = readiness.Message + " " + summary;
            }
            else if (baseStatus == "unavailable")
            {
                status = "unavailable";
            }
            else if (baseStatus == "degraded")
            {
                // The sample service can report degraded even when deployment replicas are ready; the
                // deployment being Available does not prove request latency recovered.
                status = "degraded";
            }
            else if (deployment is not null)
            {
                if (deployment.ReadyReplicas <= 0 && deployment.DesiredReplicas > 0)
                    status = "unavailable";
                else if (deployment.Status != "Available" ||
                         deployment.ReadyReplicas < deployment.DesiredReplicas)
                    status = "degraded";
            }

            IntegrationObservability.Record("health", "probe", true, IntegrationReasons.Ok);
            return new ServiceHealth(tenantId, service, status, summary, observedAt,
                Dependencies: dependencies.Count == 0 ? null : dependencies,
                Source: SampleSource, Stale: stale);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "health", "probe", reason);
            IntegrationObservability.Record("health", "probe", false, reason);
            return Unavailable(tenantId, service, now,
                $"Live sample service is unavailable ({reason}); live health could not be read.",
                dependencies);
        }
    }

    private async Task<DeploymentInfo?> ReadDeploymentAsync(
        string tenantId, string service, List<ServiceDependency> dependencies, CancellationToken ct)
    {
        if (deployments is null || !deployments.Enabled) return null;

        var listed = await deployments.ListRecentAsync(tenantId, service, ct);
        if (listed is null)
        {
            dependencies.Add(new ServiceDependency("deployment", "unavailable",
                "Kubernetes deployment state could not be read."));
            return null;
        }

        var deployment = listed.FirstOrDefault(item =>
            string.Equals(item.Name, service, StringComparison.OrdinalIgnoreCase));
        if (deployment is null)
        {
            dependencies.Add(new ServiceDependency("deployment", "not found",
                $"No deployment matched '{service}'."));
            return null;
        }

        var summary = $"{deployment.ReadyReplicas}/{deployment.DesiredReplicas} ready, image {deployment.Image}" +
                      (deployment.UpdatedAt is null ? "" : $", updated {deployment.UpdatedAt:u}");
        dependencies.Add(new ServiceDependency($"deployment {deployment.Name}", deployment.Status, summary));
        return deployment;
    }

    private async Task<(bool Ready, string Message)> ReadReadinessAsync(
        HealthProbeOptions settings, List<ServiceDependency> dependencies, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(settings.ReadyPath)) return (true, "");

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        try
        {
            var readyUrl = BuildPathUrl(settings.BaseUrl, settings.ReadyPath);
            using var response = await client.GetAsync(readyUrl, ct);
            if (!response.IsSuccessStatusCode)
            {
                dependencies.Add(new ServiceDependency("readiness /readyz", "unavailable",
                    $"Returned {(int)response.StatusCode}."));
                return (false, $"Readiness check /readyz returned {(int)response.StatusCode}.");
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, ct));
            var root = document.RootElement;
            var ready = root.ValueKind == JsonValueKind.Object &&
                        root.TryGetProperty("ready", out var readyElement) &&
                        readyElement.ValueKind == JsonValueKind.True;
            dependencies.Add(new ServiceDependency("readiness /readyz", ready ? "ready" : "not ready",
                ready ? "The service reports it is ready." : "The service reports it is not ready."));
            return ready ? (true, "") : (false, "Readiness check /readyz reports the service is not ready.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            dependencies.Add(new ServiceDependency("readiness /readyz", "unavailable", reason));
            return (false, $"Readiness check /readyz failed ({reason}).");
        }
    }

    private ServiceHealth Unavailable(
        string tenantId, string service, DateTimeOffset now, string summary,
        List<ServiceDependency> dependencies) =>
        new(tenantId, service, "unavailable", summary, now,
            Dependencies: dependencies.Count == 0 ? null : dependencies,
            Source: SampleSource, Stale: false);

    private static string BuildPathUrl(string baseUrl, string path)
    {
        var trimmed = path.Trim();
        if (!trimmed.StartsWith('/')) trimmed = "/" + trimmed;
        return $"{baseUrl.TrimEnd('/')}{trimmed}";
    }

    private static string? ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString())
            ? Truncate(value.GetString()!.Trim(), 120)
            : null;

    private static DateTimeOffset? ReadObservedAt(JsonElement root)
    {
        if (!root.TryGetProperty("observedAt", out var value) || value.ValueKind != JsonValueKind.String)
            return null;
        return DateTimeOffset.TryParse(value.GetString(), out var parsed) ? parsed : null;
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
