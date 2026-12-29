using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Mirrors a locally recorded incident into Jira. The local row stays authoritative, so a tracker
/// outage costs a reference, never the ticket.
/// </summary>
public sealed class JiraTicketPublisher(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    ILogger<JiraTicketPublisher> logger) : ITicketPublisher
{
    public const string HttpClientName = "integrations";
    public string Name => "jira";
    public bool Enabled => options.Value.Jira.Enabled;

    public async Task<TicketPublishResult> PublishAsync(IncidentTicket ticket, CancellationToken ct)
    {
        var settings = options.Value.Jira;
        if (!Enabled) return TicketPublishResult.Failed("disabled");

        var client = clients.CreateClient(HttpClientName);
        using var request = new HttpRequestMessage(
            HttpMethod.Post, new Uri(new Uri(settings.BaseUrl.TrimEnd('/') + "/"), "rest/api/2/issue"));
        request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.UserEmail}:{settings.ApiToken}")));
        request.Content = JsonContent.Create(new
        {
            fields = new
            {
                project = new { key = settings.ProjectKey },
                summary = $"[{ticket.Severity}] {ticket.Service}: {Truncate(ticket.Summary, 200)}",
                description = $"Tenant: {ticket.TenantId}\nLocal reference: {ticket.Reference}\nCreated by: {ticket.CreatedBy}",
                issuetype = new { name = settings.IssueType }
            }
        });

        try
        {
            using var response = await client.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                IntegrationObservability.LogFailure(
                    logger, "jira", "publish", IntegrationReasons.HttpError, (int)response.StatusCode);
                return TicketPublishResult.Failed(
                    $"Jira returned {(int)response.StatusCode}", IntegrationReasons.HttpError);
            }

            using var document = JsonDocument.Parse(await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, ct));
            var key = document.RootElement.ValueKind == JsonValueKind.Object &&
                      document.RootElement.TryGetProperty("key", out var value) &&
                      value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
            if (string.IsNullOrWhiteSpace(key))
            {
                IntegrationObservability.LogFailure(
                    logger, "jira", "publish", IntegrationReasons.InvalidResponse);
                return TicketPublishResult.Failed("Jira returned an invalid response",
                    IntegrationReasons.InvalidResponse);
            }
            return TicketPublishResult.Delivered(key);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or ResponseTooLargeException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "jira", "publish", reason);
            return TicketPublishResult.Failed("Jira is unavailable", reason);
        }
    }

    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max];
}
