using System.Net.Http.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// Posts a ticket event to a chat or incident webhook (Slack, Teams, PagerDuty-style). Delivery is
/// best effort and the payload carries no run goal or tool arguments.
/// </summary>
public sealed class WebhookTicketPublisher(
    IHttpClientFactory clients,
    IOptions<IntegrationOptions> options,
    ILogger<WebhookTicketPublisher> logger) : ITicketPublisher
{
    public string Name => "webhook";
    public bool Enabled => options.Value.TicketWebhook.Enabled;

    public async Task<TicketPublishResult> PublishAsync(IncidentTicket ticket, CancellationToken ct)
    {
        var settings = options.Value.TicketWebhook;
        if (!Enabled) return TicketPublishResult.Failed("disabled");

        var client = clients.CreateClient(JiraTicketPublisher.HttpClientName);
        using var request = new HttpRequestMessage(HttpMethod.Post, settings.Url);
        if (!string.IsNullOrWhiteSpace(settings.Token))
            request.Headers.TryAddWithoutValidation("Authorization", $"Bearer {settings.Token}");
        request.Content = JsonContent.Create(new
        {
            @event = "incident.created",
            reference = ticket.Reference,
            service = ticket.Service,
            severity = ticket.Severity,
            summary = ticket.Summary,
            tenant = ticket.TenantId,
            createdBy = ticket.CreatedBy,
            createdAt = ticket.CreatedAt
        });

        try
        {
            using var response = await client.SendAsync(request, ct);
            if (response.IsSuccessStatusCode) return TicketPublishResult.Delivered();
            IntegrationObservability.LogFailure(
                logger, "webhook", "publish", IntegrationReasons.HttpError, (int)response.StatusCode);
            return TicketPublishResult.Failed(
                $"Webhook returned {(int)response.StatusCode}", IntegrationReasons.HttpError);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            var reason = IntegrationObservability.Classify(ex);
            IntegrationObservability.LogFailure(logger, "webhook", "publish", reason);
            return TicketPublishResult.Failed("Webhook is unavailable", reason);
        }
    }
}
