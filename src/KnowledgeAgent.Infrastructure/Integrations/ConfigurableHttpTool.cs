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
/// Safety: values are URI-escaped before substitution, the final host must be named in the
/// configured non-empty allow-list, redirects are never followed (the dedicated client disables
/// auto-redirect and a 3xx response fails closed), response bytes are capped before parsing, and
/// the text is truncated before it reaches the model.
/// </summary>
public sealed class ConfigurableHttpTool : IAgentTool
{
    /// <summary>Named client registered with automatic redirects disabled.</summary>
    public const string HttpClientName = "external-tools";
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

        // The allow-list must be explicit; an empty list never falls back to the template host.
        if (_options.AllowedHosts.Length == 0)
            return ToolResult.Fail("The tool has no allowed hosts configured.");
        if (!_options.AllowedHosts.Contains(target.Host, StringComparer.OrdinalIgnoreCase))
            return ToolResult.Fail("The resolved host is not on this tool's allow-list.");

        var client = _clients.CreateClient(HttpClientName);
        try
        {
            using var response = await client.GetAsync(target, ct);
            // Never follow a redirect: a 3xx could point at loopback, a private address or a cloud
            // metadata endpoint outside the allow-list. The response body of a redirect is ignored.
            if (response.Headers.Location is not null ||
                ((int)response.StatusCode is >= 300 and < 400))
            {
                _logger.LogWarning("External tool {Tool} returned a redirect; it was not followed", _options.Name);
                AgentTelemetry.IntegrationCalls.Add(1, new TagList
                {
                    { "provider", _options.Name },
                    { "outcome", "failed" }
                });
                return ToolResult.Fail("The external API returned a redirect, which is not followed.");
            }

            if (!response.IsSuccessStatusCode)
            {
                AgentTelemetry.IntegrationCalls.Add(1, new TagList
                {
                    { "provider", _options.Name },
                    { "outcome", "failed" }
                });
                return ToolResult.Fail($"The external API returned {(int)response.StatusCode}.");
            }

            var body = await BoundedResponse.ReadStringAsync(
                response, IntegrationLimits.MaxResponseBytes, ct);

            AgentTelemetry.IntegrationCalls.Add(1, new TagList
            {
                { "provider", _options.Name },
                { "outcome", "succeeded" }
            });
            var text = new StringBuilder(body.Length <= MaxObservationChars ? body : body[..MaxObservationChars]);
            if (body.Length > MaxObservationChars) text.Append("…");
            return ToolResult.Ok(text.ToString());
        }
        catch (ResponseTooLargeException)
        {
            _logger.LogWarning("External tool {Tool} returned a response larger than the byte limit", _options.Name);
            AgentTelemetry.IntegrationCalls.Add(1, new TagList
            {
                { "provider", _options.Name },
                { "outcome", "failed" }
            });
            return ToolResult.Fail("The external API response was too large.");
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
