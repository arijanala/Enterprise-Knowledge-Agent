using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Integrations;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using KnowledgeAgent.Infrastructure.Integrations;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.IntegrationTests;

/// <summary>
/// Every outbound integration client is registered by the production service registration with
/// automatic redirects disabled. These tests use a real local HTTP server that answers 302 and a
/// second server that records contacts, then prove the redirect target is never requested and the
/// adapter reports its existing failure result.
/// </summary>
public sealed class IntegrationRedirectTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Fact]
    public async Task IntegrationAdaptersRejectRedirectsToLoopbackLinkLocalAndAnotherHost()
    {
        await using var target = await RecordingServer.StartAsync();
        await using var redirector = await RecordingServer.StartAsync();
        using var provider = BuildProvider(redirector.BaseUrl);

        var factory = provider.GetRequiredService<IHttpClientFactory>();
        var jiraOptions = new JiraOptions
        {
            Enabled = true, BaseUrl = redirector.BaseUrl, ProjectKey = "OPS",
            UserEmail = "bot@example.test", ApiToken = "jira-secret"
        };
        var webhookOptions = new TicketWebhookOptions
        {
            Enabled = true, Url = redirector.BaseUrl + "webhook", Token = "webhook-secret"
        };
        var healthOptions = new HealthProbeOptions
        {
            Enabled = true, BaseUrl = redirector.BaseUrl, TimeoutSeconds = 3
        };
        var logsOptions = new LogsOptions
        {
            Enabled = true, BaseUrl = redirector.BaseUrl, TimeoutSeconds = 3
        };
        var ticketingOptions = new TicketingOptions
        {
            Enabled = true, BaseUrl = redirector.BaseUrl, Token = "ticketing-secret", TimeoutSeconds = 3
        };
        var telemetryOptions = new TelemetryOptions
        {
            Enabled = true, BaseUrl = redirector.BaseUrl, Token = "telemetry-secret", TimeoutSeconds = 3
        };
        var kubernetesOptions = new KubernetesOptions
        {
            Enabled = true, BaseUrl = redirector.BaseUrl, Namespace = "ops",
            Token = "k8s-secret", TimeoutSeconds = 3
        };

        var ticketing = new HttpTicketClient(factory, Options.Create(new IntegrationOptions { Ticketing = ticketingOptions }),
            NullLogger<HttpTicketClient>.Instance);
        var telemetry = new HttpTelemetryReader(factory, Options.Create(new IntegrationOptions { Telemetry = telemetryOptions }),
            NullLogger<HttpTelemetryReader>.Instance);
        var health = new HttpServiceHealthProbe(factory, Options.Create(new IntegrationOptions { Health = healthOptions }),
            TimeProvider.System, NullLogger<HttpServiceHealthProbe>.Instance);
        var logs = new HttpLogReader(factory, Options.Create(new IntegrationOptions { Logs = logsOptions }),
            NullLogger<HttpLogReader>.Instance);
        var kubernetes = new KubernetesWorkloadClient(factory,
            Options.Create(new IntegrationOptions { Kubernetes = kubernetesOptions }),
            TimeProvider.System, NullLogger<KubernetesWorkloadClient>.Instance);
        var jira = new JiraTicketPublisher(factory, Options.Create(new IntegrationOptions { Jira = jiraOptions }),
            NullLogger<JiraTicketPublisher>.Instance);
        var webhook = new WebhookTicketPublisher(factory, Options.Create(new IntegrationOptions { TicketWebhook = webhookOptions }),
            NullLogger<WebhookTicketPublisher>.Instance);
        var ticket = new IncidentTicket(Guid.NewGuid(), "tenant-a", "INC-1", "payments-api", "SEV-2",
            "503s for a subset of merchants", "Open", "alice", DateTimeOffset.UtcNow);

        var locations = new[]
        {
            target.BaseUrl + "landing",
            "http://169.254.169.254/latest/meta-data/",
            "http://other.example.test/moved"
        };

        foreach (var location in locations)
        {
            redirector.RedirectLocation = location;

            await ExpectOriginalOnlyAsync(redirector, target, "ticketing-list", async () =>
            {
                Assert.Null(await ticketing.ListOpenAsync("tenant-a", "payments-api", default));
            });
            await ExpectOriginalOnlyAsync(redirector, target, "ticketing-create", async () =>
            {
                var created = await ticketing.CreateAsync(
                    "tenant-a", "payments-api", "SEV-2", "Checkout 503s", "alice", default);
                Assert.False(created.Succeeded);
            });
            await ExpectOriginalOnlyAsync(redirector, target, "telemetry", async () =>
            {
                Assert.Null(await telemetry.ReadRecentAsync("tenant-a", "payments-api", default));
            });
            await ExpectOriginalOnlyAsync(redirector, target, "health", async () =>
            {
                Assert.Null(await health.ProbeAsync("tenant-a", "payments-api", default));
            });
            await ExpectOriginalOnlyAsync(redirector, target, "logs", async () =>
            {
                Assert.Null(await logs.ReadRecentAsync("tenant-a", "payments-api", default));
            });
            await ExpectOriginalOnlyAsync(redirector, target, "kubernetes-list", async () =>
            {
                Assert.Null(await kubernetes.ListRecentAsync("tenant-a", "payments-api", default));
            });
            await ExpectOriginalOnlyAsync(redirector, target, "kubernetes-scale", async () =>
            {
                var scaled = await kubernetes.ScaleAsync("tenant-a", "payments-api", 2, default);
                Assert.False(scaled.Succeeded);
            });
            await ExpectOriginalOnlyAsync(redirector, target, "jira", async () =>
            {
                var published = await jira.PublishAsync(ticket, default);
                Assert.False(published.Succeeded);
            });
            await ExpectOriginalOnlyAsync(redirector, target, "webhook", async () =>
            {
                var published = await webhook.PublishAsync(ticket, default);
                Assert.False(published.Succeeded);
            });
        }

        Assert.Empty(target.Calls);
        Assert.NotEmpty(redirector.Calls);
        // The original request carried the configured token; the redirect target was never reached.
        Assert.Contains(redirector.Calls, call => call.Authorization == "Bearer ticketing-secret");
    }

    private static async Task ExpectOriginalOnlyAsync(
        RecordingServer redirector, RecordingServer target, string operation, Func<Task> call)
    {
        var before = redirector.Calls.Count;
        var targetBefore = target.Calls.Count;
        await call();
        Assert.True(redirector.Calls.Count == before + 1,
            $"{operation}: expected one original request, saw {redirector.Calls.Count - before}.");
        Assert.True(target.Calls.Count == targetBefore,
            $"{operation}: the redirect target was contacted {target.Calls.Count - targetBefore} time(s).");
    }

    private static ServiceProvider BuildProvider(string baseUrl)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Knowledge"] = "Host=localhost;Database=unused;Username=unused;Password=unused",
                ["Integrations:Jira:Enabled"] = "true",
                ["Integrations:Jira:BaseUrl"] = baseUrl,
                ["Integrations:Jira:ProjectKey"] = "OPS",
                ["Integrations:Jira:UserEmail"] = "bot@example.test",
                ["Integrations:Jira:ApiToken"] = "jira-secret",
                ["Integrations:TicketWebhook:Enabled"] = "true",
                ["Integrations:TicketWebhook:Url"] = baseUrl + "webhook",
                ["Integrations:TicketWebhook:Token"] = "webhook-secret",
                ["Integrations:Health:Enabled"] = "true",
                ["Integrations:Health:BaseUrl"] = baseUrl,
                ["Integrations:Logs:Enabled"] = "true",
                ["Integrations:Logs:BaseUrl"] = baseUrl,
                ["Integrations:Ticketing:Enabled"] = "true",
                ["Integrations:Ticketing:BaseUrl"] = baseUrl,
                ["Integrations:Ticketing:Token"] = "ticketing-secret",
                ["Integrations:Telemetry:Enabled"] = "true",
                ["Integrations:Telemetry:BaseUrl"] = baseUrl,
                ["Integrations:Telemetry:Token"] = "telemetry-secret",
                ["Integrations:Kubernetes:Enabled"] = "true",
                ["Integrations:Kubernetes:BaseUrl"] = baseUrl,
                ["Integrations:Kubernetes:Namespace"] = "ops",
                ["Integrations:Kubernetes:Token"] = "k8s-secret"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKnowledgeInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private sealed record Call(string Method, string PathAndQuery, string Authorization);

    private sealed class RecordingServer : IAsyncDisposable
    {
        private readonly List<Call> _calls = [];
        private readonly object _gate = new();
        private WebApplication? _app;

        public string BaseUrl { get; private set; } = "";
        public string? RedirectLocation { get; set; }

        public IReadOnlyList<Call> Calls
        {
            get { lock (_gate) return _calls.ToArray(); }
        }

        public static async Task<RecordingServer> StartAsync()
        {
            var server = new RecordingServer();
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            var app = builder.Build();
            server._app = app;
            app.Run(async context =>
            {
                var call = new Call(context.Request.Method,
                    $"{context.Request.Path}{context.Request.QueryString}",
                    context.Request.Headers.Authorization.ToString());
                lock (server._gate) server._calls.Add(call);

                var location = server.RedirectLocation;
                if (location is not null)
                {
                    context.Response.StatusCode = StatusCodes.Status302Found;
                    context.Response.Headers.Location = location;
                    return;
                }

                context.Response.ContentType = "application/json";
                await context.Response.WriteAsync("{\"ok\":true}");
            });

            await app.StartAsync();
            server.BaseUrl = app.Urls.First().TrimEnd('/') + "/";
            return server;
        }

        public async ValueTask DisposeAsync()
        {
            if (_app is null) return;
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
    }
}
