using KnowledgeAgent.Application;
using KnowledgeAgent.Application.Agent;
using KnowledgeAgent.Domain;
using KnowledgeAgent.Infrastructure;
using Microsoft.Extensions.Options;

namespace KnowledgeAgent.UnitTests;

public sealed class PlaybookTests
{
    private static readonly FixedTimeProvider Clock = new(new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

    private static PlaybookValidator Validator(string[]? globallyAllowed = null)
    {
        var tools = new ToolRegistry(
        [
            new StubTool("search_runbooks", requiresApproval: false),
            new StubTool("get_service_health", requiresApproval: false),
            new StubTool("get_incident_context", requiresApproval: false),
            new StubTool("restart_service", requiresApproval: true),
            new StubTool("create_incident_ticket", requiresApproval: true)
        ]);
        return new PlaybookValidator(tools, Options.Create(new AgentOptions
        {
            AllowedTools = globallyAllowed ?? []
        }));
    }

    [Fact]
    public void StarterPlaybookIsValidAndDryRunNeverExecutesWrites()
    {
        var validator = Validator();
        var starter = PlaybookService.Starter("tenant-a", "admin", Clock.GetUtcNow());

        var result = validator.Validate(starter);
        Assert.True(result.Valid, string.Join("; ", result.Errors));
        Assert.NotNull(result.Snapshot);
        Assert.Contains(result.Checks, check => check.Contains("subset of the deployment allow-list", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Checks, check => check.Contains("keep server-side human approval", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(result.Checks, check => check.Contains("Post-action verification", StringComparison.OrdinalIgnoreCase));

        var preview = validator.Preview(starter);
        Assert.True(preview.SafeToPublish);
        Assert.False(preview.WritesExecuted);
        Assert.Contains("restart_service", preview.ApprovalRequiredTools);
        Assert.Contains("get_service_health", preview.VerificationTools);
        Assert.Contains("create_incident_ticket", preview.ForbiddenTools);
    }

    [Fact]
    public void PlaybookCannotAddGloballyDisabledOrUnknownTools()
    {
        var validator = Validator(globallyAllowed: ["search_runbooks"]);
        var starter = PlaybookService.Starter("tenant-a", "admin", Clock.GetUtcNow());
        var result = validator.Validate(starter);

        Assert.False(result.Valid);
        Assert.Contains(result.Errors, error => error.Contains("disabled by the deployment allow-list", StringComparison.OrdinalIgnoreCase));

        var unknown = starter with { AllowedTools = ["drop_database"] };
        var unknownResult = validator.Validate(unknown);
        Assert.False(unknownResult.Valid);
        Assert.Contains(unknownResult.Errors, error => error.Contains("not registered", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlaybookCannotRemoveApprovalOrOmitItForPrivilegedTools()
    {
        var validator = Validator();
        var starter = PlaybookService.Starter("tenant-a", "admin", Clock.GetUtcNow());

        var removed = validator.Validate(starter with
        {
            ApprovalExpectations = [new PlaybookApprovalExpectation("restart_service", "none")]
        });
        Assert.False(removed.Valid);
        Assert.Contains(removed.Errors, error => error.Contains("cannot remove its approval requirement", StringComparison.OrdinalIgnoreCase));

        var omitted = validator.Validate(starter with { ApprovalExpectations = [] });
        Assert.False(omitted.Valid);
        Assert.Contains(omitted.Errors, error => error.Contains("explicit require_approval expectation", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlaybookRequiresVerifiableReadOnlyEvidenceAndRejectsUnsafeContent()
    {
        var validator = Validator();
        var starter = PlaybookService.Starter("tenant-a", "admin", Clock.GetUtcNow());

        var noVerification = validator.Validate(starter with { VerificationSteps = [] });
        Assert.False(noVerification.Valid);
        Assert.Contains(noVerification.Errors, error => error.Contains("post-action verification step", StringComparison.OrdinalIgnoreCase));

        var privilegedVerification = validator.Validate(starter with
        {
            VerificationSteps = [new PlaybookVerificationStep("restart_service", "claim recovered")]
        });
        Assert.False(privilegedVerification.Valid);
        Assert.Contains(privilegedVerification.Errors, error => error.Contains("must be read-only", StringComparison.OrdinalIgnoreCase));

        var noEvidence = validator.Validate(starter with { RequiredEvidenceSources = [] });
        Assert.False(noEvidence.Valid);
        Assert.Contains(noEvidence.Errors, error => error.Contains("evidence source is required", StringComparison.OrdinalIgnoreCase));

        var url = validator.Validate(starter with { GoalTemplate = "Investigate {service} using https://evil.example" });
        Assert.False(url.Valid);
        Assert.Contains(url.Errors, error => error.Contains("URLs, scripts", StringComparison.OrdinalIgnoreCase));

        var secret = validator.Validate(starter with { GoalTemplate = "Investigate {service} with api_key=abc" });
        Assert.False(secret.Valid);
        Assert.Contains(secret.Errors, error => error.Contains("URLs, scripts", StringComparison.OrdinalIgnoreCase));

        var braces = validator.Validate(starter with { GoalTemplate = "Investigate {service} with {{expression}}" });
        Assert.False(braces.Valid);
        Assert.Contains(braces.Errors, error => error.Contains("{service} placeholder", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task PublishedPlaybookVersionIsImmutableAndNewVersionIsADraft()
    {
        var store = new InMemoryPlaybookStore();
        var validator = Validator();
        var service = new PlaybookService(store, validator, Clock);
        var starter = PlaybookService.Starter("tenant-a", "admin", Clock.GetUtcNow());

        var (draft, _) = await service.CreateDraftAsync("tenant-a", "admin", starter, default);
        var published = await service.PublishAsync(draft!.Id, "tenant-a", "admin", default);
        Assert.True(published.Valid);
        var current = await service.GetAsync(draft.Id, "tenant-a", default);
        Assert.Equal(PlaybookStatus.Published, current!.Status);

        await Assert.ThrowsAsync<ConflictException>(() =>
            service.UpdateDraftAsync(draft.Id, "tenant-a", current with { Name = "changed" }, default));

        var next = await service.CreateNewVersionDraftAsync(draft.Id, "tenant-a", "admin", default);
        Assert.Equal(2, next.Version);
        Assert.Equal(PlaybookStatus.Draft, next.Status);
        Assert.NotEqual(draft.Id, next.Id);

        Assert.False(await service.ResolvePublishedAsync(next.Id, "tenant-a", default) is not null);
        var snapshot = await service.ResolvePublishedAsync(draft.Id, "tenant-a", default);
        Assert.NotNull(snapshot);
        Assert.Equal(draft.Id, snapshot!.PlaybookId);
        Assert.Equal(1, snapshot.Version);
        Assert.Equal("payments-api", snapshot.Service);

        Assert.True(await service.RetireAsync(draft.Id, "tenant-a", default));
        Assert.Null(await service.ResolvePublishedAsync(draft.Id, "tenant-a", default));
    }
}
