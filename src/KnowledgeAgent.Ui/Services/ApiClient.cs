using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAgent.Ui.Models;

namespace KnowledgeAgent.Ui.Services;

public sealed class ApiException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record PlaybookRequestPayload(
    string Name,
    string Service,
    string GoalTemplate,
    IReadOnlyList<string> AllowedTools,
    IReadOnlyList<string> RequiredEvidenceSources,
    IReadOnlyList<PlaybookApprovalExpectationDto> ApprovalExpectations,
    IReadOnlyList<PlaybookVerificationStepDto> VerificationSteps);

/// <summary>
/// Typed client for the agent API, called server-side with the user's bearer token so tokens never
/// reach the browser. The timeout is generous because a run may hold a model call for a minute.
/// </summary>
public sealed class ApiClient(HttpClient http, TokenService tokens)
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public Task<AgentRunDto> StartRunAsync(string goal, CancellationToken cancellationToken = default) =>
        SendAsync<AgentRunDto>(HttpMethod.Post, "api/agent/runs",
            JsonContent.Create(new { goal }, options: JsonOptions), cancellationToken);

    public Task<AgentRunDto> StartPlaybookRunAsync(Guid playbookId, CancellationToken cancellationToken = default) =>
        SendAsync<AgentRunDto>(HttpMethod.Post, $"api/agent/playbooks/{playbookId}/runs", null, cancellationToken);

    // ------------------------------------------------------------ model settings (administrator)

    public Task<ModelSettingsDto> GetModelSettingsAsync(CancellationToken cancellationToken = default) =>
        SendAsync<ModelSettingsDto>(HttpMethod.Get, "api/admin/model-settings", null, cancellationToken);

    public Task<ModelSettingsDto> SelectModelAsync(string model, CancellationToken cancellationToken = default) =>
        SendAsync<ModelSettingsDto>(HttpMethod.Put, "api/admin/model-settings",
            JsonContent.Create(new { model }, options: JsonOptions), cancellationToken);

    public Task<ModelConnectionTestDto> TestModelConnectionAsync(CancellationToken cancellationToken = default) =>
        SendAsync<ModelConnectionTestDto>(HttpMethod.Post, "api/admin/model-settings/test", null, cancellationToken);

    // ------------------------------------------------------------ playbooks

    public async Task<IReadOnlyList<PlaybookDto>> ListPublishedPlaybooksAsync(
        CancellationToken cancellationToken = default) =>
        await SendListAsync<PlaybookDto>("api/agent/playbooks", cancellationToken);

    public async Task<IReadOnlyList<PlaybookDto>> ListPlaybooksAsync(
        CancellationToken cancellationToken = default) =>
        await SendListAsync<PlaybookDto>("api/admin/playbooks", cancellationToken);

    public async Task<PlaybookDto?> GetPlaybookAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"api/admin/playbooks/{id}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<PlaybookDto>(JsonOptions, cancellationToken);
    }

    public async Task<IReadOnlyList<PlaybookToolDto>> ListPlaybookToolsAsync(
        CancellationToken cancellationToken = default) =>
        await SendListAsync<PlaybookToolDto>("api/admin/playbooks/tools", cancellationToken);

    public Task<PlaybookDto> CreatePlaybookAsync(PlaybookRequestPayload payload, CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDto>(HttpMethod.Post, "api/admin/playbooks",
            JsonContent.Create(payload, options: JsonOptions), cancellationToken);

    public Task<PlaybookDto> UpdatePlaybookAsync(Guid id, PlaybookRequestPayload payload,
        CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDto>(HttpMethod.Put, $"api/admin/playbooks/{id}",
            JsonContent.Create(payload, options: JsonOptions), cancellationToken);

    public Task<PlaybookDto> NewPlaybookVersionAsync(Guid id, CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDto>(HttpMethod.Post, $"api/admin/playbooks/{id}/new-version", null, cancellationToken);

    public Task<PlaybookDto> CreateStarterPlaybookAsync(CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDto>(HttpMethod.Post, "api/admin/playbooks/starter", null, cancellationToken);

    public Task<PlaybookValidationDto> ValidatePlaybookAsync(Guid id, CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookValidationDto>(HttpMethod.Post, $"api/admin/playbooks/{id}/validate", null, cancellationToken);

    public Task<PlaybookDryRunDto> DryRunPlaybookAsync(Guid id, CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDryRunDto>(HttpMethod.Post, $"api/admin/playbooks/{id}/dry-run", null, cancellationToken);

    public Task<PlaybookDto> PublishPlaybookAsync(Guid id, CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDto>(HttpMethod.Post, $"api/admin/playbooks/{id}/publish", null, cancellationToken);

    public Task<PlaybookDto> RetirePlaybookAsync(Guid id, CancellationToken cancellationToken = default) =>
        SendAsync<PlaybookDto>(HttpMethod.Post, $"api/admin/playbooks/{id}/retire", null, cancellationToken);

    public async Task<IReadOnlyList<AgentRunDto>> ListRunsAsync(
        string? status = null, DateOnly? from = null, DateOnly? to = null, int take = 20, int skip = 0,
        CancellationToken cancellationToken = default, bool shared = false)
    {
        var query = new List<string> { $"take={take}" };
        if (skip > 0) query.Add($"skip={skip}");
        if (!string.IsNullOrWhiteSpace(status)) query.Add($"status={Uri.EscapeDataString(status.Trim())}");
        if (from is not null) query.Add($"from={from.Value:yyyy-MM-dd}");
        if (to is not null) query.Add($"to={to.Value:yyyy-MM-dd}");
        if (shared) query.Add("shared=true");
        return await SendListAsync<AgentRunDto>("api/agent/runs?" + string.Join('&', query), cancellationToken);
    }

    /// <summary>How many runs the same filters match, so the pager can show how many pages exist.</summary>
    public async Task<int> CountRunsAsync(
        string? status = null, DateOnly? from = null, DateOnly? to = null,
        CancellationToken cancellationToken = default, bool shared = false)
    {
        var query = new List<string>();
        if (!string.IsNullOrWhiteSpace(status)) query.Add($"status={Uri.EscapeDataString(status.Trim())}");
        if (from is not null) query.Add($"from={from.Value:yyyy-MM-dd}");
        if (to is not null) query.Add($"to={to.Value:yyyy-MM-dd}");
        if (shared) query.Add("shared=true");
        var path = query.Count == 0
            ? "api/agent/runs/count"
            : "api/agent/runs/count?" + string.Join('&', query);
        return (await SendAsync<RunCountDto>(HttpMethod.Get, path, null, cancellationToken)).Total;
    }

    public async Task<AgentRunDetailDto?> GetRunAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"api/agent/runs/{id}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AgentRunDetailDto>(JsonOptions, cancellationToken);
    }

    public async Task<IReadOnlyList<ApprovalContextDto>> ListPendingApprovalContextsAsync(
        CancellationToken cancellationToken = default) =>
        await SendListAsync<ApprovalContextDto>("api/agent/approvals", cancellationToken);

    public Task<AgentRunDto> DecideAsync(
        Guid runId, Guid approvalId, string decision, string? comment, CancellationToken cancellationToken = default) =>
        SendAsync<AgentRunDto>(HttpMethod.Post, $"api/agent/runs/{runId}/approvals/{approvalId}",
            JsonContent.Create(new { decision, comment }, options: JsonOptions), cancellationToken);

    public Task<AgentRunDto> CancelRunAsync(Guid runId, CancellationToken cancellationToken = default) =>
        SendAsync<AgentRunDto>(HttpMethod.Post, $"api/agent/runs/{runId}/cancel", content: null, cancellationToken);

    /// <summary>Replaces the teams a run is shared with; an empty list makes it private again.</summary>
    public Task<AgentRunDto> ShareRunAsync(
        Guid runId, IReadOnlyList<string> groups, CancellationToken cancellationToken = default) =>
        SendAsync<AgentRunDto>(HttpMethod.Put, $"api/agent/runs/{runId}/share",
            JsonContent.Create(new { groups }, options: JsonOptions), cancellationToken);

    /// <summary>
    /// Opens the run's event stream. The caller owns and disposes the response; headers are read
    /// before the body, so the client timeout does not cut a long run short.
    /// </summary>
    public async Task<HttpResponseMessage> OpenRunEventsAsync(
        Guid runId, int after, CancellationToken cancellationToken = default)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, $"api/agent/runs/{runId}/events?after={after}");
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", await tokens.GetAccessTokenAsync(cancellationToken));
        return await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    // ------------------------------------------------------------ services

    public async Task<IReadOnlyList<ServiceHealthDto>> ListServicesAsync(
        CancellationToken cancellationToken = default) =>
        await SendListAsync<ServiceHealthDto>("api/services", cancellationToken);

    // ------------------------------------------------------------ incidents

    public async Task<IncidentListDto> ListIncidentsAsync(
        string? service = null, string? status = "open", CancellationToken cancellationToken = default)
    {
        var query = new List<string> { $"status={Uri.EscapeDataString(status ?? "open")}" };
        if (!string.IsNullOrWhiteSpace(service)) query.Add($"service={Uri.EscapeDataString(service)}");
        return await SendAsync<IncidentListDto>(HttpMethod.Get,
            "api/incidents?" + string.Join('&', query), content: null, cancellationToken);
    }

    public async Task ResolveIncidentAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Post, $"api/admin/incidents/{id}/resolve",
            content: null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    // ------------------------------------------------------------ audit (administrator)

    public async Task<IReadOnlyList<AuditEntryDto>> ListAuditAsync(
        int take = 100, CancellationToken cancellationToken = default) =>
        await SendListAsync<AuditEntryDto>(
            $"api/admin/audit?take={Math.Clamp(take, 1, 200)}", cancellationToken);

    // ------------------------------------------------------------ documents (administrator)

    public async Task<AdminDocumentPageDto> ListDocumentsAsync(
        string? query = null, CancellationToken cancellationToken = default)
    {
        var path = string.IsNullOrWhiteSpace(query)
            ? "api/admin/documents"
            : $"api/admin/documents?query={Uri.EscapeDataString(query)}";
        return await SendAsync<AdminDocumentPageDto>(HttpMethod.Get, path, null, cancellationToken);
    }

    public async Task<AdminDocumentDto?> GetDocumentAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, $"api/admin/documents/{id}", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound) return null;
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<AdminDocumentDto>(JsonOptions, cancellationToken);
    }

    public async Task UploadDocumentAsync(
        Stream content, string fileName, string? contentType, string? department,
        CancellationToken cancellationToken = default)
    {
        using var form = new MultipartFormDataContent();
        var file = new StreamContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue(
            string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType);
        form.Add(file, "file", fileName);
        if (!string.IsNullOrWhiteSpace(department)) form.Add(new StringContent(department), "department");

        using var response = await SendCoreAsync(HttpMethod.Post, "api/admin/documents", form, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task DeleteDocumentAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var response = await SendCoreAsync(HttpMethod.Delete, $"api/admin/documents/{id}", null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary>Grant principals in the tenant, for picking a subject in the access explainer.</summary>
    public async Task<IReadOnlyList<PrincipalDto>> ListPrincipalsAsync(
        string? query = null, int take = 100, CancellationToken cancellationToken = default)
    {
        var path = $"api/admin/principals?take={Math.Clamp(take, 1, 200)}";
        if (!string.IsNullOrWhiteSpace(query)) path += $"&q={Uri.EscapeDataString(query.Trim())}";
        return await SendListAsync<PrincipalDto>(path, cancellationToken);
    }

    public async Task<AccessCheckDto> CheckDocumentAccessAsync(
        Guid id, string subject, string? groups, string? roles, CancellationToken cancellationToken = default)
    {
        var query = new List<string> { $"subject={Uri.EscapeDataString(subject)}" };
        if (!string.IsNullOrWhiteSpace(groups)) query.Add($"groups={Uri.EscapeDataString(groups)}");
        if (!string.IsNullOrWhiteSpace(roles)) query.Add($"roles={Uri.EscapeDataString(roles)}");
        return await SendAsync<AccessCheckDto>(HttpMethod.Get,
            $"api/admin/documents/{id}/access?" + string.Join('&', query), null, cancellationToken);
    }

    public async Task ReplaceGrantsAsync(
        Guid id, IReadOnlyList<DocumentGrantDto> grants, CancellationToken cancellationToken = default)
    {
        var payload = new { grants = grants.Select(grant => new { grant.PrincipalType, grant.PrincipalId }) };
        using var response = await SendCoreAsync(HttpMethod.Put, $"api/admin/documents/{id}/grants",
            JsonContent.Create(payload, options: JsonOptions), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    private async Task<T> SendAsync<T>(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(method, path, content, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<T>(JsonOptions, cancellationToken)
            ?? throw new ApiException(502, "The API returned an empty response.");
    }

    private async Task<IReadOnlyList<T>> SendListAsync<T>(string path, CancellationToken cancellationToken)
    {
        using var response = await SendCoreAsync(HttpMethod.Get, path, null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadFromJsonAsync<List<T>>(JsonOptions, cancellationToken) ?? [];
    }

    private async Task<HttpResponseMessage> SendCoreAsync(
        HttpMethod method, string path, HttpContent? content, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Bearer", await tokens.GetAccessTokenAsync(cancellationToken));
        return await http.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;

        var statusCode = (int)response.StatusCode;
        var message = string.IsNullOrWhiteSpace(response.ReasonPhrase)
            ? "The agent API rejected the request."
            : response.ReasonPhrase!;

        try
        {
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            if (root.TryGetProperty("detail", out var detail) && detail.ValueKind == JsonValueKind.String)
                message = detail.GetString()!;
            else if (root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Object)
            {
                var first = errors.EnumerateObject().FirstOrDefault();
                if (first.Value.ValueKind == JsonValueKind.Array && first.Value.GetArrayLength() > 0)
                    message = first.Value[0].GetString() ?? message;
            }
            else if (root.TryGetProperty("title", out var title) && title.ValueKind == JsonValueKind.String)
                message = title.GetString()!;
        }
        catch (JsonException)
        {
            // Keep the HTTP reason phrase when the body is not JSON.
        }

        response.Dispose();
        throw new ApiException(statusCode, message);
    }
}
