using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace KnowledgeAgent.TestSupport;

public enum LocalMockBehavior
{
    Ok,
    Unavailable,
    Timeout,
    Malformed
}

public sealed record RecordedCall(string Method, string PathAndQuery, string? Authorization, string? Body);

public sealed record TicketPayload(
    string Reference,
    string Service,
    string Severity,
    string Status,
    string Summary,
    string? CreatedAt = null);

public sealed record SignalPayload(
    string Kind,
    string Name,
    string Status,
    string? Value = null,
    string? Summary = null,
    string? ObservedAt = null);

/// <summary>
/// A real local HTTP server that implements the documented ticketing and telemetry contracts.
/// It listens on 127.0.0.1 on an ephemeral port and records every request, so adapters can be
/// validated over real sockets without an external service or account.
/// </summary>
public sealed class LocalIntegrationServer : IAsyncDisposable
{
    private readonly List<RecordedCall> _calls = [];
    private readonly object _gate = new();
    private WebApplication? _app;

    public string BaseUrl { get; private set; } = "";
    public string? RequiredToken { get; set; }
    public List<TicketPayload> Tickets { get; } = [];
    public List<SignalPayload> Signals { get; } = [];
    public LocalMockBehavior TicketsBehavior { get; set; } = LocalMockBehavior.Ok;
    public LocalMockBehavior SignalsBehavior { get; set; } = LocalMockBehavior.Ok;
    public LocalMockBehavior CreateBehavior { get; set; } = LocalMockBehavior.Ok;
    public TimeSpan Delay { get; set; } = TimeSpan.FromSeconds(2);
    public string CreateReference { get; set; } = "OPS-100";
    public bool CreateReturnsNoReference { get; set; }

    public IReadOnlyList<RecordedCall> Calls
    {
        get { lock (_gate) return _calls.ToArray(); }
    }

    public static async Task<LocalIntegrationServer> StartAsync(Action<LocalIntegrationServer>? configure = null)
    {
        var server = new LocalIntegrationServer();
        configure?.Invoke(server);

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        server._app = app;

        app.MapGet("/tickets", server.GetTicketsAsync);
        app.MapPost("/tickets", server.CreateTicketAsync);
        app.MapGet("/signals", server.GetSignalsAsync);

        await app.StartAsync();
        server.BaseUrl = app.Urls.First().TrimEnd('/') + "/";
        return server;
    }

    private async Task GetTicketsAsync(HttpContext context)
    {
        await RecordAsync(context);
        if (!IsAuthorized(context))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        try
        {
            if (TicketsBehavior == LocalMockBehavior.Unavailable)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (TicketsBehavior == LocalMockBehavior.Timeout)
            {
                await Task.Delay(Delay, context.RequestAborted);
            }
            else if (TicketsBehavior == LocalMockBehavior.Malformed)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"unexpected\":[]}", context.RequestAborted);
                return;
            }

            await context.Response.WriteAsJsonAsync(new { tickets = Tickets }, context.RequestAborted);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client timed out or closed the connection.
        }
    }

    private async Task CreateTicketAsync(HttpContext context)
    {
        await RecordAsync(context);
        if (!IsAuthorized(context))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        try
        {
            if (CreateBehavior == LocalMockBehavior.Unavailable)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (CreateBehavior == LocalMockBehavior.Timeout)
            {
                await Task.Delay(Delay, context.RequestAborted);
            }
            else if (CreateBehavior == LocalMockBehavior.Malformed)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("not-json", context.RequestAborted);
                return;
            }

            context.Response.StatusCode = StatusCodes.Status201Created;
            if (CreateReturnsNoReference)
                await context.Response.WriteAsJsonAsync(new { }, context.RequestAborted);
            else
                await context.Response.WriteAsJsonAsync(
                    new { reference = CreateReference }, context.RequestAborted);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client timed out or closed the connection.
        }
    }

    private async Task GetSignalsAsync(HttpContext context)
    {
        await RecordAsync(context);
        if (!IsAuthorized(context))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        try
        {
            if (SignalsBehavior == LocalMockBehavior.Unavailable)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
            if (SignalsBehavior == LocalMockBehavior.Timeout)
            {
                await Task.Delay(Delay, context.RequestAborted);
            }
            else if (SignalsBehavior == LocalMockBehavior.Malformed)
            {
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"other\":[]}", context.RequestAborted);
                return;
            }

            await context.Response.WriteAsJsonAsync(new { signals = Signals }, context.RequestAborted);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException)
        {
            // The client timed out or closed the connection.
        }
    }

    private async Task RecordAsync(HttpContext context)
    {
        string? body = null;
        if (HttpMethods.IsPost(context.Request.Method))
        {
            using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
            body = await reader.ReadToEndAsync(context.RequestAborted);
        }

        var call = new RecordedCall(
            context.Request.Method,
            $"{context.Request.Path}{context.Request.QueryString}",
            context.Request.Headers.Authorization.ToString(),
            body);
        lock (_gate) _calls.Add(call);
    }

    private bool IsAuthorized(HttpContext context)
    {
        if (string.IsNullOrWhiteSpace(RequiredToken)) return true;
        var header = context.Request.Headers.Authorization.ToString();
        return string.Equals(header, "Bearer " + RequiredToken, StringComparison.Ordinal);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        await _app.StopAsync();
        await _app.DisposeAsync();
        _app = null;
    }
}
