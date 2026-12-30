using KnowledgeAgent.Application;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class ModelSettingsTests
{
    private sealed class FakeTester(ModelConnectionStatus status) : IModelConnectionTester
    {
        public int Calls { get; private set; }
        public Task<ModelConnectionTestResult> TestAsync(string model, CancellationToken ct)
        {
            Calls++;
            return Task.FromResult(new ModelConnectionTestResult(
                model, "opencode", status, status.ToString(), DateTimeOffset.UnixEpoch));
        }
    }

    private sealed class FakeProbe(bool reachable) : IModelCliProbe
    {
        public Task<CliProbeResult> ProbeAsync(CancellationToken ct) =>
            Task.FromResult(new CliProbeResult(reachable, reachable ? "CLI responds." : "not installed"));
    }

    private static (ModelSelectionService Selection, ModelSettingsService Settings, InMemoryModelSettingsStore Store, FakeTester Tester) Build(
        ModelConnectionStatus status = ModelConnectionStatus.Success, bool cliReachable = true)
    {
        var options = Options.Create(new OpenCodeOptions
        {
            Model = "opencode/big-pickle",
            AllowedModels = ["opencode/big-pickle", "opencode/minimax-free"]
        });
        var store = new InMemoryModelSettingsStore();
        var selection = new ModelSelectionService(options, store);
        var tester = new FakeTester(status);
        var service = new ModelSettingsService(selection, store, tester, new FakeProbe(cliReachable),
            new FixedTimeProvider(DateTimeOffset.UnixEpoch));
        return (selection, service, store, tester);
    }

    [Fact]
    public void SelectionOnlyAllowsConfiguredModelsAndIgnoresInvalidStoredSelection()
    {
        var (selection, _, _, _) = Build();

        Assert.True(selection.IsAllowed("opencode/big-pickle"));
        Assert.False(selection.IsAllowed("https://evil.example/v1"));
        Assert.False(selection.IsAllowed("paid/model"));
        Assert.Equal("opencode/big-pickle", selection.ResolveActiveModel(null));
        Assert.Equal("opencode/big-pickle", selection.ResolveActiveModel("paid/model"));
        Assert.Equal("opencode/big-pickle", selection.DefaultModel);
    }

    [Fact]
    public async Task SelectedModelBecomesActiveAndPersists()
    {
        var (selection, settings, store, _) = Build();

        await Assert.ThrowsAsync<DocumentValidationException>(() =>
            settings.SelectAsync("unknown/model", default));
        Assert.Null(await store.GetSelectedModelAsync(default));

        var selected = await settings.SelectAsync("opencode/minimax-free", default);
        Assert.Equal("opencode/minimax-free", selected);
        Assert.Equal("opencode/minimax-free", await selection.GetActiveModelAsync(default));
        var info = await settings.GetInfoAsync(default);
        Assert.Equal("opencode/minimax-free", info.ActiveModel);
        Assert.False(info.UsingDefaultModel);
        Assert.Equal(["opencode/big-pickle", "opencode/minimax-free"], info.AllowedModels);
        Assert.Equal("opencode", info.ProviderRoute);
    }

    [Theory]
    [InlineData(ModelConnectionStatus.RateLimited)]
    [InlineData(ModelConnectionStatus.Timeout)]
    [InlineData(ModelConnectionStatus.ProviderUnavailable)]
    [InlineData(ModelConnectionStatus.MalformedResponse)]
    [InlineData(ModelConnectionStatus.Success)]
    public async Task ConnectionTestResultAndTimestampArePersistedForEveryStatus(ModelConnectionStatus status)
    {
        var (_, settings, store, tester) = Build(status);
        var result = await settings.TestAsync(default);
        Assert.Equal(status, result.Status);
        Assert.Equal("opencode/big-pickle", result.Model);
        Assert.Equal(1, tester.Calls);
        var stored = await store.GetLastTestAsync(default);
        Assert.Equal(status, stored!.Status);
        Assert.Equal(result.TestedAt, stored.TestedAt);
        var info = await settings.GetInfoAsync(default);
        Assert.Equal(status, info.LastTest!.Status);
        Assert.True(info.CliReachable);
    }

    [Fact]
    public void OpenCodeFailureClassificationSeparatesRateLimitMalformedAndUnavailable()
    {
        Assert.Equal(ModelConnectionStatus.RateLimited,
            OpenCodeCliClient.ClassifyFailure(new LlmUnavailableException("OpenCode provider rate limit reached.", statusCode: 429)));
        Assert.Equal(ModelConnectionStatus.MalformedResponse,
            OpenCodeCliClient.ClassifyFailure(new LlmUnavailableException("LLM provider returned no usable text.", statusCode: 502)));
        Assert.Equal(ModelConnectionStatus.MalformedResponse,
            OpenCodeCliClient.ClassifyFailure(new LlmUnavailableException("LLM provider output exceeded the configured limit.", statusCode: 502)));
        Assert.Equal(ModelConnectionStatus.ProviderUnavailable,
            OpenCodeCliClient.ClassifyFailure(new LlmUnavailableException("LLM provider is unavailable.")));
    }

    [Fact]
    public async Task CliReachabilityIsReportedSeparatelyFromProviderConnectivity()
    {
        var (_, settings, _, _) = Build(ModelConnectionStatus.ProviderUnavailable, cliReachable: true);
        var info = await settings.GetInfoAsync(default);
        Assert.True(info.CliReachable);
        Assert.Null(info.LastTest);
        Assert.False(info.UsingDefaultModel == false);
    }
}
