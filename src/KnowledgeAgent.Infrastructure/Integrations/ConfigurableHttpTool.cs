using System.Diagnostics;
using System.Text;
using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Infrastructure.Tools;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.Infrastructure.Integrations;

/// <summary>
/// A read-only GET tool declared in configuration. This is the integration seam for an external API
/// (status page, CMDB, inventory) without adding a tool implementation per system.
///
/// Safety: values are URI-escaped before substitution, the final host must be on the configured
/// allow-list, and the response is truncated before it reaches the model.
/// </summary>
public sealed class ConfigurableHttpTool : IAgentTool
{
    private const int MaxObservationChars = 3500;
    private readonly ExternalToolOptions _options;
    private readonly IHttpClientFactory _clients;
    private readonly ILogger<ConfigurableHttpTool> _logger;

    public ConfigurableHttpTool(
        ExternalToolOptions options, IHttpClientFactory clients, ILogger<ConfigurableHttpTool> logger)
    {
        _options = options;
        _clients = clients;
        _logger = logger;
        Descriptor = new ToolDescriptor(
            options.Name.Trim(),
            options.Description.Trim(),
            options.Parameters.Select(name => new ToolParameter(name, "string", $"Value for {name}.")).ToArray(),
            options.RequiresApproval);
    }

    public ToolDescriptor Descriptor { get; }

    public async Task<ToolResult> InvokeAsync(
        IReadOnlyDictionary<string, string> arguments, ToolInvocationContext context, CancellationToken ct)
    {
        var url = _options.UrlTemplate;
        foreach (var parameter in _options.Parameters)
        {
            var value = ToolArguments.Get(arguments, parameter);
            if (value is null) return ToolResult.Fail($"The '{parameter}' argument is required.");
            url = url.Replace("{" + parameter + "}", Uri.EscapeDataString(value), StringComparison.OrdinalIgnoreCase);
        }

        if (!Uri.TryCreate(url, UriKind.Absolute, out var target) ||
            target.Scheme is not ("http" or "https"))
            return ToolResult.Fail("The configured URL template could not be resolved.");

        var allowed = _options.AllowedHosts.Length == 0
            ? [new Uri(_options.UrlTemplate.Replace("{", "").Replace("}", "")).Host]
            : _options.AllowedHosts;
        if (!allowed.Contains(target.Host, StringComparer.OrdinalIgnoreCase))
            return ToolResult.Fail("The resolved host is not on this tool's allow-list.");

        var client = _clients.CreateClient(JiraTicketPublisher.HttpClientName);
        try
        {
            using var response = await client.GetAsync(target, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
            {
                AgentTelemetry.IntegrationCalls.Add(1, new TagList
                {
                    { "provider", _options.Name },
                    { "outcome", "failed" }
                });
                return ToolResult.Fail($"The external API returned {(int)response.StatusCode}.");
            }

            AgentTelemetry.IntegrationCalls.Add(1, new TagList
            {
                { "provider", _options.Name },
                { "outcome", "succeeded" }
            });
            var text = new StringBuilder(body.Length <= MaxObservationChars ? body : body[..MaxObservationChars]);
            if (body.Length > MaxObservationChars) text.Append("…");
            return ToolResult.Ok(text.ToString());
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            _logger.LogWarning("External tool {Tool} failed: {ErrorType}", _options.Name, ex.GetType().Name);
            AgentTelemetry.IntegrationCalls.Add(1, new TagList
            {
                { "provider", _options.Name },
                { "outcome", "failed" }
            });
            return ToolResult.Fail("The external API is unavailable.");
        }
    }
}
