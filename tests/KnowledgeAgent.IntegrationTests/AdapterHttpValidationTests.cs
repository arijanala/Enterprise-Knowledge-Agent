using System.Text.Json;
using KnowledgeAgent.Application;
using KnowledgeAgent.Infrastructure.Integrations;
using KnowledgeAgent.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.IntegrationTests;

/// <summary>
/// Validates the ticketing and telemetry adapters against a real local HTTP server (Kestrel on
/// 127.0.0.1). The existing unit tests keep covering the stub-handler paths; these tests exercise
/// sockets, headers, timeouts and response limits end to end.
/// </summary>
public sealed class AdapterHttpValidationTests
{
    [Fact]
    public async Task TicketingAdapterReadsAndCreatesTicketsAgainstALocalHttpService()
    {
        await using var server = await LocalIntegrationServer.StartAsync(server =>
        {
            server.RequiredToken = "local-token";
            server.Tickets.Add(new TicketPayload("OPS-42", "payments-api", "SEV-2", "open",
                "Checkout 503s", "2026-12-28T09:00:00Z"));
            server.Tickets.Add(new TicketPayload("OPS-43", "payments-api", "SEV-3", "open",
                "Second ticket", "2026-12-28T09:10:00Z"));
            server.Tickets.Add(new TicketPayload("OPS-44", "payments-api", "SEV-4", "open",
                "Third ticket", "2026-12-28T09:20:00Z"));
            server.CreateReference = "OPS-50";
        });
        var client = TicketingClient(server, token: "local-token", timeoutSeconds: 3, maxTickets: 2);

        var tickets = await client.ListOpenAsync("tenant-a", "payments-api", default);

        Assert.NotNull(tickets);
        Assert.Equal(2, tickets!.Count);
        Assert.Equal("OPS-42", tickets[0].Reference);
        Assert.Equal("Checkout 503s", tickets[0].Summary);
        Assert.Equal(DateTimeOffset.Parse("2026-12-28T09:00:00Z"), tickets[0].CreatedAt);
        var read = Assert.Single(server.Calls, call => call.Method == "GET");
        Assert.Equal("/tickets?status=open&service=payments-api", read.PathAndQuery);
        Assert.Equal("Bearer local-token", read.Authorization);

        var created = await client.CreateAsync(
            "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default);

        Assert.True(created.Succeeded);
        Assert.Equal("OPS-50", created.Reference);
        var post = Assert.Single(server.Calls, call => call.Method == "POST");
        Assert.Equal("/tickets", post.PathAndQuery);
        Assert.Equal("Bearer local-token", post.Authorization);
        var body = JsonDocument.Parse(post.Body!);
        Assert.Equal("payments-api", body.RootElement.GetProperty("service").GetString());
        Assert.Equal("SEV-2", body.RootElement.GetProperty("severity").GetString());
        Assert.Equal("Checkout 503s", body.RootElement.GetProperty("summary").GetString());
        Assert.Equal("alice", body.RootElement.GetProperty("requestedBy").GetString());
        Assert.Equal("tenant-a", body.RootElement.GetProperty("tenant").GetString());
    }

    [Fact]
    public async Task TicketingAdapterFailsClosedOnUnavailableUnauthorizedMalformedAndMissingReference()
    {
        await using var unavailable = await LocalIntegrationServer.StartAsync(server =>
        {
            server.TicketsBehavior = LocalMockBehavior.Unavailable;
            server.CreateBehavior = LocalMockBehavior.Unavailable;
        });
        var unavailableClient = TicketingClient(unavailable, token: null, timeoutSeconds: 3, maxTickets: 10);
        Assert.Null(await unavailableClient.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await unavailableClient.CreateAsync(
            "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default)).Succeeded);

        await using var guarded = await LocalIntegrationServer.StartAsync(server => server.RequiredToken = "expected");
        var wrongToken = TicketingClient(guarded, token: "wrong", timeoutSeconds: 3, maxTickets: 10);
        Assert.Null(await wrongToken.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await wrongToken.CreateAsync(
            "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default)).Succeeded);

        await using var malformed = await LocalIntegrationServer.StartAsync(server =>
        {
            server.TicketsBehavior = LocalMockBehavior.Malformed;
            server.CreateBehavior = LocalMockBehavior.Malformed;
        });
        var malformedClient = TicketingClient(malformed, token: null, timeoutSeconds: 3, maxTickets: 10);
        Assert.Null(await malformedClient.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await malformedClient.CreateAsync(
            "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default)).Succeeded);

        await using var noReference = await LocalIntegrationServer.StartAsync(server => server.CreateReturnsNoReference = true);
        var noReferenceClient = TicketingClient(noReference, token: null, timeoutSeconds: 3, maxTickets: 10);
        Assert.False((await noReferenceClient.CreateAsync(
            "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default)).Succeeded);
    }

    [Fact]
    public async Task TicketingAdapterTimesOutAgainstASlowLocalHttpService()
    {
        await using var server = await LocalIntegrationServer.StartAsync(server =>
        {
            server.Delay = TimeSpan.FromSeconds(2);
            server.TicketsBehavior = LocalMockBehavior.Timeout;
            server.CreateBehavior = LocalMockBehavior.Timeout;
        });
        var client = TicketingClient(server, token: null, timeoutSeconds: 1, maxTickets: 10);

        Assert.Null(await client.ListOpenAsync("tenant-a", "payments-api", default));
        Assert.False((await client.CreateAsync(
            "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default)).Succeeded);
    }

    [Fact]
    public async Task TelemetryAdapterReadsBoundedSignalsAgainstALocalHttpService()
    {
        await using var server = await LocalIntegrationServer.StartAsync(server =>
        {
            server.RequiredToken = "telemetry-token";
            server.Signals.Add(new SignalPayload("alert", "HighErrorRate", "firing", "4.1%",
                "5xx above threshold", "2026-12-28T09:25:00Z"));
            server.Signals.Add(new SignalPayload("metric", "http_5xx_rate", "normal", "0.1%"));
            server.Signals.Add(new SignalPayload("event", "deploy_completed", "ok", null, "version 1.4.2"));
        });
        var reader = TelemetryReader(server, token: "telemetry-token", timeoutSeconds: 3, maxSignals: 2);

        var signals = await reader.ReadRecentAsync("tenant-a", "payments-api", default);

        Assert.NotNull(signals);
        Assert.Equal(2, signals!.Count);
        Assert.Equal("HighErrorRate", signals[0].Name);
        Assert.Equal("firing", signals[0].Status);
        Assert.Equal("4.1%", signals[0].Value);
        var request = Assert.Single(server.Calls);
        Assert.Equal("/signals?service=payments-api", request.PathAndQuery);
        Assert.Equal("Bearer telemetry-token", request.Authorization);
    }

    [Fact]
    public async Task TelemetryAdapterFailsClosedOnUnavailableUnauthorizedMalformedAndTimeout()
    {
        await using var unavailable = await LocalIntegrationServer.StartAsync(server =>
            server.SignalsBehavior = LocalMockBehavior.Unavailable);
        Assert.Null(await TelemetryReader(unavailable, token: null, timeoutSeconds: 3, maxSignals: 10)
            .ReadRecentAsync("tenant-a", "payments-api", default));

        await using var guarded = await LocalIntegrationServer.StartAsync(server => server.RequiredToken = "expected");
        Assert.Null(await TelemetryReader(guarded, token: "wrong", timeoutSeconds: 3, maxSignals: 10)
            .ReadRecentAsync("tenant-a", "payments-api", default));

        await using var malformed = await LocalIntegrationServer.StartAsync(server =>
            server.SignalsBehavior = LocalMockBehavior.Malformed);
        Assert.Null(await TelemetryReader(malformed, token: null, timeoutSeconds: 3, maxSignals: 10)
            .ReadRecentAsync("tenant-a", "payments-api", default));

        await using var slow = await LocalIntegrationServer.StartAsync(server =>
        {
            server.Delay = TimeSpan.FromSeconds(2);
            server.SignalsBehavior = LocalMockBehavior.Timeout;
        });
        Assert.Null(await TelemetryReader(slow, token: null, timeoutSeconds: 1, maxSignals: 10)
            .ReadRecentAsync("tenant-a", "payments-api", default));
    }

    private static HttpTicketClient TicketingClient(
        LocalIntegrationServer server, string? token, int timeoutSeconds, int maxTickets) =>
        new(new RealHttpClientFactory(),
            Options.Create(Settings(ticketing: new TicketingOptions
            {
                Enabled = true,
                BaseUrl = server.BaseUrl,
                Token = token,
                TimeoutSeconds = timeoutSeconds,
                MaxTickets = maxTickets
            })),
            NullLogger<HttpTicketClient>.Instance);

    private static HttpTelemetryReader TelemetryReader(
        LocalIntegrationServer server, string? token, int timeoutSeconds, int maxSignals) =>
        new(new RealHttpClientFactory(),
            Options.Create(Settings(telemetry: new TelemetryOptions
            {
                Enabled = true,
                BaseUrl = server.BaseUrl,
                Token = token,
                TimeoutSeconds = timeoutSeconds,
                MaxSignals = maxSignals
            })),
            NullLogger<HttpTelemetryReader>.Instance);

    private static IntegrationOptions Settings(
        TicketingOptions? ticketing = null, TelemetryOptions? telemetry = null) => new()
    {
        Ticketing = ticketing ?? new TicketingOptions(),
        Telemetry = telemetry ?? new TelemetryOptions()
    };

    private sealed class RealHttpClientFactory : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new();
    }
}
