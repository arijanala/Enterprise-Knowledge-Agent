using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using KnowledgeAgent.Api;
using KnowledgeAgent.Api.RateLimiting;
using KnowledgeAgent.Application;
using KnowledgeAgent.Infrastructure;
using KnowledgeAgent.Infrastructure.Integrations;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using OpenTelemetry.Metrics;
using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Host.UseSerilog((context, services, configuration) =>
{
    configuration
        .ReadFrom.Configuration(context.Configuration)
        .ReadFrom.Services(services)
        .Enrich.FromLogContext()
        .Enrich.WithProperty("Application", "KnowledgeAgent.Api");
    if (context.HostingEnvironment.IsDevelopment()) configuration.WriteTo.Console();
    else configuration.WriteTo.Console(new CompactJsonFormatter());
});

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<SafeExceptionHandler>();
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
builder.Services.AddOpenApi();
builder.Services.AddKnowledgeInfrastructure(builder.Configuration);
builder.Services.AddKnowledgeObservability(builder.Configuration, "KnowledgeAgent.Api");
builder.Services.AddKnowledgeHealthChecks();
// Runs execute on this host; the sweep fails rows left Running by a crashed replica.
builder.Services.AddHostedService<AgentRunRecoveryWorker>();
// Only active when Agent:QueueRuns is set; drains the durable queue.
builder.Services.AddHostedService<QueuedAgentRunWorker>();

var issuer = builder.Configuration["Authentication:Authority"] ?? "http://localhost:8180/realms/knowledge-agent";
// Containers reach Keycloak over the Compose network while clients use a public URL.
// MetadataAddress keeps key discovery working internally; ValidIssuer accepts the public
// issuer that appears in tokens. Both default to Authority for host-only deployments.
var metadataAddress = builder.Configuration["Authentication:MetadataAddress"];
var validIssuer = builder.Configuration["Authentication:ValidIssuer"] ?? issuer;
var requireHttpsMetadata = builder.Configuration.GetValue<bool?>("Authentication:RequireHttpsMetadata")
    ?? !builder.Environment.IsDevelopment();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(options =>
{
    options.Authority = issuer;
    options.MetadataAddress = string.IsNullOrWhiteSpace(metadataAddress)
        ? issuer.TrimEnd('/') + "/.well-known/openid-configuration"
        : metadataAddress;
    options.Audience = builder.Configuration["Authentication:Audience"] ?? "knowledge-api";
    options.RequireHttpsMetadata = requireHttpsMetadata;
    options.MapInboundClaims = false;
    options.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true,
        ValidIssuer = validIssuer,
        ValidateAudience = true,
        ValidateLifetime = true,
        ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = "preferred_username",
        RoleClaimType = "roles"
    };
    options.Events = new JwtBearerEvents
    {
        OnTokenValidated = context =>
        {
            if (string.IsNullOrWhiteSpace(context.Principal?.FindFirst("tenant_id")?.Value))
            {
                context.Fail("The tenant_id claim is required.");
                return Task.CompletedTask;
            }
            if (context.Principal.Identity is ClaimsIdentity identity)
                NormalizeRealmRoles(identity);
            return Task.CompletedTask;
        },
        OnAuthenticationFailed = context =>
        {
            context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("Authentication")
                .LogWarning("JWT validation failed: {FailureType}", context.Exception.GetType().Name);
            return Task.CompletedTask;
        },
        OnChallenge = async context =>
        {
            context.HandleResponse();
            if (context.Response.HasStarted) return;
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Status = StatusCodes.Status401Unauthorized,
                Title = "Unauthorized",
                Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier }
            });
        },
        OnForbidden = async context =>
        {
            if (context.Response.HasStarted) return;
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "Forbidden",
                Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier }
            });
        }
    };
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy("Employee", policy => policy.RequireAuthenticatedUser().RequireRole("employee", "administrator"));
    options.AddPolicy("Administrator", policy => policy.RequireAuthenticatedUser().RequireRole("administrator"));
});

// Rate-limit counters are shared through Redis when it is configured. Connection failures during
// startup are tolerated: the limiter degrades to a process-local window until Redis recovers.
var rateLimitRedis = builder.Configuration["RateLimiting:RedisConfiguration"];
if (!string.IsNullOrWhiteSpace(rateLimitRedis))
{
    var redisOptions = ConfigurationOptions.Parse(rateLimitRedis);
    redisOptions.AbortOnConnectFail = false;
    builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(redisOptions));
}

builder.Services.AddSingleton(services => new RateLimitFactory(
    services.GetService<IConnectionMultiplexer>(),
    services.GetRequiredService<ILogger<RateLimitFactory>>()));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("search", context => RateLimitPartition.Get(
        PartitionKey(context),
        key => context.RequestServices.GetRequiredService<RateLimitFactory>()
            .Create("search", key, permitLimit: 60, window: TimeSpan.FromMinutes(1))));
    // A run holds a model concurrency slot for its whole plan, so cap starts per user per minute.
    options.AddPolicy("agent", context => RateLimitPartition.Get(
        PartitionKey(context),
        key => context.RequestServices.GetRequiredService<RateLimitFactory>()
            .Create("agent", key, permitLimit: 10, window: TimeSpan.FromMinutes(1))));
    options.OnRejected = async (context, cancellationToken) =>
    {
        var retryAfter = context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retry)
            ? Math.Max(1, (int)Math.Ceiling(retry.TotalSeconds))
            : 60;
        context.HttpContext.Response.Headers.RetryAfter = retryAfter.ToString(CultureInfo.InvariantCulture);
        await context.HttpContext.Response.WriteAsJsonAsync(new ProblemDetails
        {
            Status = StatusCodes.Status429TooManyRequests,
            Title = "Rate limit exceeded",
            Extensions = { ["traceId"] = context.HttpContext.TraceIdentifier }
        }, cancellationToken);
    };
});

var app = builder.Build();

app.Logger.LogInformation("KnowledgeAgent API starting; content root {ContentRoot}", app.Environment.ContentRootPath);
IntegrationObservability.ReportConfiguration(
    app.Logger, app.Services.GetRequiredService<IOptions<IntegrationOptions>>().Value);

if (app.Configuration.GetValue("Database:AutoMigrate", false))
{
    using var scope = app.Services.CreateScope();
    var database = scope.ServiceProvider.GetRequiredService<KnowledgeDbContext>();
    await database.Database.MigrateAsync();
    app.Logger.LogInformation("Database migrations applied");
}

app.UseExceptionHandler();
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging(options =>
{
    options.MessageTemplate = "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    options.GetLevel = (httpContext, _, exception) =>
        exception is not null || httpContext.Response.StatusCode >= 500
            ? LogEventLevel.Error
            : httpContext.Request.Path.StartsWithSegments("/health") || httpContext.Request.Path.StartsWithSegments("/metrics")
                ? LogEventLevel.Debug
                : LogEventLevel.Information;
    options.EnrichDiagnosticContext = (diagnosticContext, httpContext) =>
    {
        diagnosticContext.Set("CorrelationId", httpContext.TraceIdentifier);
        diagnosticContext.Set("TenantId", httpContext.User.FindFirst("tenant_id")?.Value ?? "anonymous");
    };
});
app.UseAuthentication();
app.UseRateLimiter();
app.UseAuthorization();

app.MapHealthChecks("/health/live", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = _ => false,
    ResponseWriter = WriteHealthResponse
}).AllowAnonymous();
app.MapHealthChecks("/health/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = registration => registration.Tags.Contains("ready"),
    ResponseWriter = WriteHealthResponse
}).AllowAnonymous();
app.MapPrometheusScrapingEndpoint("/metrics").AllowAnonymous();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.UseSwaggerUI(options =>
    {
        options.RoutePrefix = "swagger";
        options.SwaggerEndpoint("/openapi/v1.json", "KnowledgeAgent API v1");
        options.DocumentTitle = "KnowledgeAgent API";
    });
}

app.MapKnowledgeApi();
app.MapDocumentApi();
app.MapAgentApi();
app.MapModelSettingsApi();
app.MapPlaybookApi();
app.Run();

static void NormalizeRealmRoles(ClaimsIdentity identity)
{
    var raw = identity.FindFirst("realm_access")?.Value;
    if (string.IsNullOrWhiteSpace(raw)) return;
    try
    {
        using var document = JsonDocument.Parse(raw);
        if (!document.RootElement.TryGetProperty("roles", out var array) || array.ValueKind != JsonValueKind.Array) return;
        var existing = identity.FindAll("roles").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        foreach (var role in array.EnumerateArray())
        {
            if (role.ValueKind == JsonValueKind.String && role.GetString() is { Length: > 0 } value && existing.Add(value))
                identity.AddClaim(new Claim("roles", value));
        }
    }
    catch (JsonException)
    {
        // Ignore malformed realm_access claims.
    }
}

static string PartitionKey(HttpContext context) =>
    $"{context.User.FindFirst("tenant_id")?.Value ?? "anonymous"}:{context.User.FindFirst("sub")?.Value ?? context.Connection.RemoteIpAddress?.ToString() ?? "unknown"}";

static Task WriteHealthResponse(HttpContext context, HealthReport report)
{
    context.Response.ContentType = "application/json";
    return context.Response.WriteAsJsonAsync(new
    {
        status = report.Status.ToString(),
        checks = report.Entries.Select(entry => new { name = entry.Key, status = entry.Value.Status.ToString() })
    });
}

public partial class Program;
