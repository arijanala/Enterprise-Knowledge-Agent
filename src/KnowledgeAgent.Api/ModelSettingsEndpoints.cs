using System.Security.Claims;
using KnowledgeAgent.Application;
using Microsoft.AspNetCore.Mvc;

namespace KnowledgeAgent.Api;

public sealed record SelectModelRequest(string Model);

public sealed record ModelConnectionTestResponse(
    string Model,
    string Route,
    string Status,
    string Message,
    DateTimeOffset TestedAt);

public sealed record ModelSettingsResponse(
    string ActiveModel,
    string DefaultModel,
    string ProviderRoute,
    string CliRoute,
    bool ModelConfigured,
    bool UsingDefaultModel,
    IReadOnlyList<string> AllowedModels,
    ModelConnectionTestResponse? LastTest,
    bool CliReachable,
    string? CliDetail,
    bool ProviderConnectivityConfirmed,
    string Notice);

public static class ModelSettingsEndpoints
{
    public const string ProviderNotice =
        "Hosted models send prompts to the configured provider and may have rate limits or changing free availability. " +
        "The model is never switched automatically when it fails or is rate-limited. Provider credentials stay in the deployment-level OpenCode configuration and are never shown here.";

    public static IEndpointRouteBuilder MapModelSettingsApi(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup("/api/admin/model-settings").RequireAuthorization("Administrator");

        admin.MapGet("", async (ModelSettingsService settings, CancellationToken ct) =>
            Results.Ok(ToResponse(await settings.GetInfoAsync(ct))));

        admin.MapPut("", async (SelectModelRequest body, ClaimsPrincipal user, ModelSettingsService settings,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(body.Model) || body.Model.Length > 128)
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["model"] = ["Select one of the deployment-configured allowed models."]
                });
            try
            {
                var selected = await settings.SelectAsync(body.Model, ct);
                await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                    "model.settings.select", "model-settings", selected,
                    $"model={selected};route={settings.RouteFor(selected)}", http.TraceIdentifier, ct);
                return Results.Ok(ToResponse(await settings.GetInfoAsync(ct)));
            }
            catch (DocumentValidationException ex)
            {
                return Results.ValidationProblem(new Dictionary<string, string[]>
                {
                    ["model"] = [ex.Message]
                });
            }
        });

        admin.MapPost("/test", async (ClaimsPrincipal user, ModelSettingsService settings,
            IAuditLog audit, HttpContext http, CancellationToken ct) =>
        {
            var result = await settings.TestAsync(ct);
            await audit.RecordAsync(RequestScope.Tenant(user), RequestScope.Subject(user), RequestScope.DisplayName(user),
                "model.settings.test", "model-settings", result.Model,
                $"model={result.Model};status={result.Status};route={result.Route}", http.TraceIdentifier, ct);
            return Results.Ok(ToTestResponse(result));
        });

        return app;
    }

    private static ModelSettingsResponse ToResponse(ModelSettingsInfo info) => new(
        info.ActiveModel,
        info.DefaultModel,
        info.ProviderRoute,
        "OpenCode CLI",
        info.ModelConfigured,
        info.UsingDefaultModel,
        info.AllowedModels,
        info.LastTest is null ? null : ToTestResponse(info.LastTest),
        info.CliReachable,
        info.CliDetail,
        info.LastTest?.Status == ModelConnectionStatus.Success,
        ProviderNotice);

    private static ModelConnectionTestResponse ToTestResponse(ModelConnectionTestResult result) => new(
        result.Model,
        result.Route,
        result.Status.ToString(),
        result.Message,
        result.TestedAt);
}
