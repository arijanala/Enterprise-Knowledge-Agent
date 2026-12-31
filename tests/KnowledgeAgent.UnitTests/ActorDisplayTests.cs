using KnowledgeAgent.Ui.Models;

namespace KnowledgeAgent.UnitTests;

public sealed class ActorDisplayTests
{
    [Fact]
    public void DisplayNameIsPreferredWhenPresent()
    {
        Assert.Equal("Alice Example", ActorDisplay.Label("sub-123", "Alice Example"));
    }

    [Fact]
    public void UsernameSnapshotIsUsedWhenNoDisplayNameExists()
    {
        Assert.Equal("alice.username", ActorDisplay.Label("sub-123", "alice.username"));
    }

    [Fact]
    public void HistoricalRecordWithOnlySubjectIdUsesShortenedFallback()
    {
        var label = ActorDisplay.Label(
            "12345678-9abc-def0-1234-56789abcdef0", displayName: null);

        Assert.Equal("Unknown user (12345678…)", label);
        Assert.Contains("12345678", label);
    }

    [Fact]
    public void MissingIdentityShowsPlainUnknownUser()
    {
        Assert.Equal("Unknown user", ActorDisplay.Label(null, null));
        Assert.Equal("Unknown user", ActorDisplay.Label("   ", "  "));
    }

    [Fact]
    public void SystemAndPolicyActorsHaveReadableLabels()
    {
        Assert.Equal("System", ActorDisplay.Label("system", null));
        Assert.Equal("Policy", ActorDisplay.Label("policy", null));
    }
}
