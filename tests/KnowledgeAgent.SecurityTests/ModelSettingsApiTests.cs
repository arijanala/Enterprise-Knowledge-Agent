using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using KnowledgeAgent.Application;

namespace KnowledgeAgent.SecurityTests;

public sealed class ModelSettingsApiTests
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static TestWebApplicationFactory Factory(ModelConnectionStatus? status = null) =>
        new(settings: new Dictionary<string, string?>
        {
            ["OpenCode:Model"] = "opencode/big-pickle",
            ["OpenCode:AllowedModels:0"] = "opencode/big-pickle",
            ["OpenCode:AllowedModels:1"] = "opencode/minimax-free"
        });

    [Fact]
    public async Task OnlyAnAdministratorCanReadOrChangeModelSettings()
    {
        using var factory = Factory();
        using var employee = factory.Client("alice", "tenant-a", "employee", "engineering");
        using var anonymous = factory.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await anonymous.GetAsync("/api/admin/model-settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await employee.GetAsync("/api/admin/model-settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await employee.PutAsJsonAsync("/api/admin/model-settings",
                new { model = "opencode/minimax-free" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await employee.PostAsync("/api/admin/model-settings/test", null)).StatusCode);

        using var admin = factory.Client("admin", "tenant-a", "administrator");
        var settings = await admin.GetFromJsonAsync<SettingsDto>("/api/admin/model-settings", Json);
        Assert.Equal("opencode/big-pickle", settings!.ActiveModel);
        Assert.Equal("opencode", settings.ProviderRoute);
        Assert.Equal("OpenCode CLI", settings.CliRoute);
        Assert.True(settings.ModelConfigured);
        Assert.True(settings.CliReachable);
        Assert.Equal(["opencode/big-pickle", "opencode/minimax-free"], settings.AllowedModels);
        Assert.Contains("prompts to the configured provider", settings.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("rate limits", settings.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("never shown", settings.Notice, StringComparison.OrdinalIgnoreCase);
        Assert.False(settings.ProviderConnectivityConfirmed);
    }

    [Fact]
    public async Task ModelSelectionRejectsAnythingOutsideTheDeploymentAllowList()
    {
        using var factory = Factory();
        using var admin = factory.Client("admin", "tenant-a", "administrator");

        var arbitrary = await admin.PutAsJsonAsync("/api/admin/model-settings",
            new { model = "https://evil.example/v1" });
        var paid = await admin.PutAsJsonAsync("/api/admin/model-settings",
            new { model = "paid/model" });
        var empty = await admin.PutAsJsonAsync("/api/admin/model-settings", new { model = "" });

        Assert.Equal(HttpStatusCode.BadRequest, arbitrary.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, paid.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        var current = await admin.GetFromJsonAsync<SettingsDto>("/api/admin/model-settings", Json);
        Assert.Equal("opencode/big-pickle", current!.ActiveModel);
        Assert.Null(await factory.ModelSettings.GetSelectedModelAsync(default));

        var accepted = await admin.PutAsJsonAsync("/api/admin/model-settings",
            new { model = "opencode/minimax-free" });
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal("opencode/minimax-free", await factory.ModelSettings.GetSelectedModelAsync(default));
    }

    [Fact]
    public async Task SelectedModelIsEffectiveForNewRunsAndSnapshotsDoNotChange()
    {
        using var factory = Factory();
        using var admin = factory.Client("admin", "tenant-a", "administrator");
        using var alice = factory.Client("alice", "tenant-a", "employee", "engineering");

        var first = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "check payments-api health" });
        var firstRun = await first.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal("opencode/big-pickle", firstRun!.Model);

        var selected = await admin.PutAsJsonAsync("/api/admin/model-settings",
            new { model = "opencode/minimax-free" });
        Assert.Equal(HttpStatusCode.OK, selected.StatusCode);

        var second = await alice.PostAsJsonAsync("/api/agent/runs", new { goal = "check payments-api again" });
        var secondRun = await second.Content.ReadFromJsonAsync<RunDto>(Json);
        Assert.Equal("opencode/minimax-free", secondRun!.Model);

        var detail = await alice.GetFromJsonAsync<RunDetailDto>($"/api/agent/runs/{firstRun.Id}", Json);
        Assert.Equal("opencode/big-pickle", detail!.Run.Model);
    }

    [Fact]
    public async Task ConnectionTestRecordsDistinctResultAndTimestampWithoutSecrets()
    {
        using var factory = Factory();
        factory.ModelTester.Status = ModelConnectionStatus.RateLimited;
        factory.ModelTester.Message = "The provider is rate-limited.";
        using var admin = factory.Client("admin", "tenant-a", "administrator");

        var first = await admin.PostAsync("/api/admin/model-settings/test", null);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var result = await first.Content.ReadFromJsonAsync<TestDto>(Json);
        Assert.Equal("RateLimited", result!.Status);
        Assert.Equal("opencode/big-pickle", result.Model);
        Assert.NotEqual(default, result.TestedAt);

        factory.ModelTester.Status = ModelConnectionStatus.Timeout;
        var second = await admin.PostAsync("/api/admin/model-settings/test", null);
        var secondResult = await second.Content.ReadFromJsonAsync<TestDto>(Json);
        Assert.Equal("Timeout", secondResult!.Status);

        var settings = await admin.GetFromJsonAsync<SettingsDto>("/api/admin/model-settings", Json);
        Assert.Equal("Timeout", settings!.LastTest!.Status);
        Assert.Equal(2, factory.ModelTester.Calls);

        var raw = await admin.GetStringAsync("/api/admin/model-settings");
        Assert.DoesNotContain("apiToken", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("password", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bearer", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("secret", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OPENCODE_API_KEY", raw, StringComparison.OrdinalIgnoreCase);
        Assert.All(factory.Audit.Entries.Where(entry => entry.Action.StartsWith("model.settings")),
            entry =>
            {
                Assert.DoesNotContain("bearer", entry.Detail ?? "", StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("password", entry.Detail ?? "", StringComparison.OrdinalIgnoreCase);
            });
    }

    private sealed record SettingsDto(
        string ActiveModel, string DefaultModel, string ProviderRoute, string CliRoute,
        bool ModelConfigured, bool UsingDefaultModel, List<string> AllowedModels,
        TestDto? LastTest, bool CliReachable, string? CliDetail, bool ProviderConnectivityConfirmed, string Notice);

    private sealed record TestDto(string Model, string Route, string Status, string Message, DateTimeOffset TestedAt);

    private sealed record RunDto(Guid Id, string Status, string? Model);

    private sealed record RunDetailDto(RunDto Run);
}
