using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// A small Kubernetes adapter. It reads deployments from the apps/v1 API and changes one
/// deployment's replica count through the scale subresource. Both calls are time-bounded and
/// fail closed: an unavailable API returns null or a failed result, never invented state.
/// </summary>
public sealed class KubernetesWorkloadClient(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    TimeProvider clock,
    ILogger<KubernetesWorkloadClient> logger) : IDeploymentReader, IDeploymentScaler
{
    /// <summary>Named HTTP client with redirects disabled and optional cluster CA trust.</summary>
    public const string HttpClientName = "kubernetes";

    public bool Enabled => options.Value.Kubernetes.Enabled;

    public async Task<IReadOnlyList<DeploymentInfo>?> ListRecentAsync(
        string tenantId, string? service, CancellationToken ct)
    {
        var settings = options.Value.Kubernetes;
        if (!Enabled) return null;

        var client = clients.CreateClient(HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            var url = $"{settings.BaseUrl.TrimEnd('/')}/apis/apps/v1/namespaces/" +
                      $"{Uri.EscapeDataString(settings.Namespace)}/deployments";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddAuthorization(request, settings.Token);
            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                IntegrationObservability.LogFailure(
                    logger, "kubernetes", "list", IntegrationReasons.HttpError, (int)response.StatusCode);
                IntegrationObservability.Record("kubernetes", "list", false, IntegrationReasons.HttpError);
                return null;
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("items", out var items) ||
                items.ValueKind != JsonValueKind.Array)
            {
                IntegrationObservability.LogFailure(
                    logger, "kubernetes", "list", IntegrationReasons.InvalidResponse);
                IntegrationObservability.Record("kubernetes", "list", false, IntegrationReasons.InvalidResponse);
                return null;
            }

            var deployments = new List<DeploymentInfo>();
            foreach (var item in items.EnumerateArray())
            {
                var info = Read(item);
                if (info is null) continue;
                if (service is not null && !Matches(info.Name, service)) continue;
                deployments.Add(info);
            }

            var truncated = deployments.Count > settings.MaxDeployments;
            if (truncated)
                IntegrationObservability.LogLimit(
                    logger, "kubernetes", "list", "MaxDeployments", settings.MaxDeployments);
            IntegrationObservability.Record(
                "kubernetes", "list", true, truncated ? IntegrationReasons.LimitReached : IntegrationReasons.Ok);
            return deployments
                .OrderByDescending(deployment => deployment.UpdatedAt ?? DateTimeOffset.MinValue)
                .Take(settings.MaxDeployments)
                .ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "kubernetes", "list", reason);
            IntegrationObservability.Record("kubernetes", "list", false, reason);
            return null;
        }
    }

    public async Task<DeploymentScaleResult> ScaleAsync(
        string tenantId, string service, int replicas, CancellationToken ct)
    {
        var settings = options.Value.Kubernetes;
        if (!Enabled) return DeploymentScaleResult.Failed("The Kubernetes integration is not enabled.");

        var name = service.Trim().ToLowerInvariant();
        if (!IsValidName(name))
            return DeploymentScaleResult.Failed(
                "The service name is not a valid Kubernetes deployment name.");
        if (replicas < 1 || replicas > settings.MaxReplicas)
        {
            if (replicas > settings.MaxReplicas)
                IntegrationObservability.LogLimit(
                    logger, "kubernetes", "scale", "MaxReplicas", settings.MaxReplicas);
            return DeploymentScaleResult.Failed(
                $"Replicas must be between 1 and {settings.MaxReplicas}.");
        }

        var client = clients.CreateClient(HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            var url = $"{settings.BaseUrl.TrimEnd('/')}/apis/apps/v1/namespaces/" +
                      $"{Uri.EscapeDataString(settings.Namespace)}/deployments/" +
                      $"{Uri.EscapeDataString(name)}/scale";
            using var request = new HttpRequestMessage(HttpMethod.Patch, url);
            AddAuthorization(request, settings.Token);
            request.Content = new StringContent(
                JsonSerializer.Serialize(new { spec = new { replicas } }),
                Encoding.UTF8,
                "application/merge-patch+json");

            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                IntegrationObservability.LogFailure(
                    logger, "kubernetes", "scale", IntegrationReasons.HttpError, (int)response.StatusCode);
                IntegrationObservability.Record("kubernetes", "scale", false, IntegrationReasons.HttpError);
                var status = (int)response.StatusCode;
                // 408 and 5xx can arrive after the API server applied the patch. The adapter cannot
                // prove the write did not happen, so the outcome stays unknown. Other 4xx/3xx answers
                // are a known rejection (redirects are never followed).
                if (status == 408 || status >= 500)
                {
                    return DeploymentScaleResult.Unknown(
                        $"The Kubernetes API returned {status} after the scale request was sent; the change may have " +
                        "been applied. The outcome is unknown and the request will not be retried automatically.");
                }
                return DeploymentScaleResult.Failed(
                    $"The Kubernetes API returned {status}; the scale request was rejected and no change was applied.");
            }

            IntegrationObservability.Record("kubernetes", "scale", true, IntegrationReasons.Ok);
            var observed = await TryReadObservedReplicasAsync(response, name, timeout.Token);
            var acceptedAt = clock.GetUtcNow();
            var message = observed is { } observedReplicas
                ? $"The Kubernetes API accepted the scale request for {replicas} replica(s) for deployment '{name}' " +
                  $"in namespace '{settings.Namespace}' and reports {observedReplicas} desired replica(s) at {acceptedAt:u}."
                : $"The Kubernetes API accepted the scale request for {replicas} replica(s) for deployment '{name}' " +
                  $"in namespace '{settings.Namespace}' at {acceptedAt:u}; the returned desired replica count was not verified.";
            return DeploymentScaleResult.Scaled(message);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "kubernetes", "scale", reason);
            IntegrationObservability.Record("kubernetes", "scale", false, reason);
            return DeploymentScaleResult.Unknown(
                "The Kubernetes API is unavailable, timed out or lost the connection after the scale request was sent; " +
                "the change may have been applied. The outcome is unknown and the request will not be retried automatically.");
        }
    }

    private static void AddAuthorization(HttpRequestMessage request, string? token)
    {
        // Set the header on each request instead of a shared HttpClient, so a token never leaks
        // into a pooled client or another handler's request.
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    /// <summary>
    /// Reads the scale response with the shared byte cap. The request was already accepted, so a
    /// missing, oversized or malformed body only means the returned replica count is unverified.
    /// </summary>
    private async Task<int?> TryReadObservedReplicasAsync(
        HttpResponseMessage response, string name, CancellationToken ct)
    {
        try
        {
            var body = await BoundedResponse.ReadStringAsync(response, IntegrationLimits.MaxResponseBytes, ct);
            if (string.IsNullOrWhiteSpace(body)) return null;
            using var document = JsonDocument.Parse(body);
            return ReadInt(document.RootElement, "spec", "replicas")
                   ?? ReadInt(document.RootElement, "status", "replicas");
        }
        catch (Exception ex) when (ex is JsonException or ResponseTooLargeException or HttpRequestException or TaskCanceledException)
        {
            logger.LogWarning(
                "Kubernetes scale response could not be verified: {Reason}",
                IntegrationObservability.Classify(ex));
            return null;
        }
    }

    private static DeploymentInfo? Read(JsonElement item)
    {
        // Kubernetes items are objects. Arrays and scalars are ignored instead of throwing from
        // TryGetProperty, so a malformed response never escapes as an uncaught exception.
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("metadata", out var metadata) ||
            metadata.ValueKind != JsonValueKind.Object ||
            !metadata.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String)
            return null;
        var name = nameElement.GetString();
        if (string.IsNullOrWhiteSpace(name)) return null;

        var desired = ReadInt(item, "spec", "replicas") ?? 1;
        var ready = ReadInt(item, "status", "readyReplicas") ?? 0;
        var image = ReadImage(item);
        var updated = ReadLastUpdate(item, metadata);
        return new DeploymentInfo(name, image, desired, ready, Status(desired, ready), updated);
    }

    private static string Status(int desired, int ready) =>
        desired > 0 && ready >= desired ? "Available"
        : ready == 0 ? "Unavailable"
        : "Progressing";

    private static int? ReadInt(JsonElement root, string section, string property)
    {
        if (!root.TryGetProperty(section, out var node) || node.ValueKind != JsonValueKind.Object)
            return null;
        if (!node.TryGetProperty(property, out var value) || value.ValueKind != JsonValueKind.Number)
            return null;
        return value.TryGetInt32(out var number) ? number : null;
    }

    private static string ReadImage(JsonElement item)
    {
        if (item.ValueKind != JsonValueKind.Object ||
            !item.TryGetProperty("spec", out var spec) || spec.ValueKind != JsonValueKind.Object ||
            !spec.TryGetProperty("template", out var template) || template.ValueKind != JsonValueKind.Object ||
            !template.TryGetProperty("spec", out var podSpec) || podSpec.ValueKind != JsonValueKind.Object ||
            !podSpec.TryGetProperty("containers", out var containers) ||
            containers.ValueKind != JsonValueKind.Array ||
            containers.GetArrayLength() == 0 ||
            containers[0].ValueKind != JsonValueKind.Object)
            return "unknown";
        return containers[0].TryGetProperty("image", out var image) &&
               image.ValueKind == JsonValueKind.String
            ? image.GetString() ?? "unknown"
            : "unknown";
    }

    private static DateTimeOffset? ReadLastUpdate(JsonElement item, JsonElement metadata)
    {
        DateTimeOffset? latest = null;
        if (item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("status", out var status) &&
            status.ValueKind == JsonValueKind.Object &&
            status.TryGetProperty("conditions", out var conditions) &&
            conditions.ValueKind == JsonValueKind.Array)
        {
            foreach (var condition in conditions.EnumerateArray())
            {
                if (condition.ValueKind != JsonValueKind.Object ||
                    !condition.TryGetProperty("lastUpdateTime", out var stamp) ||
                    stamp.ValueKind != JsonValueKind.String)
                    continue;
                if (!DateTimeOffset.TryParse(stamp.GetString(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var parsed))
                    continue;
                if (latest is null || parsed > latest) latest = parsed;
            }
        }

        if (latest is null && metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("creationTimestamp", out var created) &&
            created.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var createdStamp))
            latest = createdStamp;

        return latest;
    }

    private static bool Matches(string deploymentName, string service)
    {
        var wanted = service.Trim();
        return deploymentName.Equals(wanted, StringComparison.OrdinalIgnoreCase) ||
               deploymentName.StartsWith(wanted + "-", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Deployment names are DNS subdomains: lowercase letters, digits, '-' and '.'.</summary>
    internal static bool IsValidName(string name) =>
        name.Length is >= 1 and <= 253 &&
        name[0] != '-' && name[0] != '.' &&
        name[^1] != '-' && name[^1] != '.' &&
        name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '.');

}
