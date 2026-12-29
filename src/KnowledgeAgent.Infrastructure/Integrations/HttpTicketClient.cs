using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Application.Integrations;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Configurable ticketing adapter. Reads open tickets with <c>GET {BaseUrl}/tickets?status=open</c>
/// and creates one with <c>POST {BaseUrl}/tickets</c>. Both calls are time-bounded and bounded in
/// size, and any failure returns null or a failed result so incident context reports ticketing as
/// unavailable instead of inventing or falling back to local rows.
/// </summary>
public sealed class HttpTicketClient(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    ILogger<HttpTicketClient> logger) : ITicketReader, ITicketCreator
{
    public bool Enabled => options.Value.Ticketing.Enabled;

    public async Task<IReadOnlyList<TicketSummary>?> ListOpenAsync(
        string tenantId, string? service, CancellationToken ct)
    {
        var settings = options.Value.Ticketing;
        if (!Enabled) return null;

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            var url = $"{settings.BaseUrl.TrimEnd('/')}/tickets?status=open";
            if (!string.IsNullOrWhiteSpace(service))
                url += $"&service={Uri.EscapeDataString(service.Trim())}";
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            AddToken(request, settings.Token);
            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Ticket list failed with status {StatusCode}", (int)response.StatusCode);
                Record("list", false);
                return null;
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("tickets", out var tickets) ||
                tickets.ValueKind != JsonValueKind.Array)
            {
                Record("list", false);
                return null;
            }

            var results = new List<TicketSummary>();
            foreach (var item in tickets.EnumerateArray())
            {
                if (results.Count >= settings.MaxTickets) break;
                if (item.ValueKind != JsonValueKind.Object) continue;
                var reference = ReadString(item, "reference");
                var summary = ReadString(item, "summary");
                if (string.IsNullOrWhiteSpace(reference) || string.IsNullOrWhiteSpace(summary))
                    continue;

                results.Add(new TicketSummary(
                    Truncate(reference, 64),
                    Truncate(ReadString(item, "service") ?? service ?? "unknown", 80),
                    Truncate(ReadString(item, "severity") ?? "unknown", 20),
                    Truncate(ReadString(item, "status") ?? "open", 40),
                    Truncate(summary, 300),
                    ParseDate(ReadString(item, "createdAt"))));
            }

            Record("list", true);
            return results;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            logger.LogWarning("Ticket list failed: {ErrorType}", ex.GetType().Name);
            Record("list", false);
            return null;
        }
    }

    public async Task<TicketCreateResult> CreateAsync(
        string tenantId, string service, string severity, string summary, string requestedBy, CancellationToken ct)
    {
        var settings = options.Value.Ticketing;
        if (!Enabled) return TicketCreateResult.Failed("The ticketing integration is not enabled.");

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(settings.TimeoutSeconds));

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post, $"{settings.BaseUrl.TrimEnd('/')}/tickets");
            AddToken(request, settings.Token);
            request.Content = JsonContent.Create(new
            {
                service,
                severity,
                summary,
                requestedBy,
                tenant = tenantId
            });

            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Ticket creation failed with status {StatusCode}", (int)response.StatusCode);
                Record("create", false);
                return TicketCreateResult.Failed(
                    $"The ticketing API returned {(int)response.StatusCode}; no ticket was created.");
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, timeout.Token));
            var reference = document.RootElement.ValueKind == JsonValueKind.Object
                ? ReadString(document.RootElement, "reference")
                : null;
            if (string.IsNullOrWhiteSpace(reference))
            {
                Record("create", false);
                return TicketCreateResult.Failed(
                    "The ticketing API did not return a ticket reference; treat the ticket as not created.");
            }

            Record("create", true);
            return TicketCreateResult.Created(Truncate(reference, 64));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            logger.LogWarning("Ticket creation failed: {ErrorType}", ex.GetType().Name);
            Record("create", false);
            return TicketCreateResult.Failed("The ticketing system is unavailable; no ticket was created.");
        }
    }

    private static void AddToken(HttpRequestMessage request, string? token)
    {
        if (!string.IsNullOrWhiteSpace(token))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private static string? ReadString(JsonElement item, string property) =>
        item.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static DateTimeOffset? ParseDate(string? value) =>
        DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
            ? parsed
            : null;

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "…";

    private static void Record(string operation, bool succeeded) =>
        AgentTelemetry.IntegrationCalls.Add(1, new TagList
        {
            { "provider", "ticketing" },
            { "operation", operation },
            { "outcome", succeeded ? "succeeded" : "failed" }
        });
}
