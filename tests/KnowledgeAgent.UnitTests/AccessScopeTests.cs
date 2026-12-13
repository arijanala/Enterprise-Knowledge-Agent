using KnowledgeAgent.Domain;

namespace KnowledgeAgent.UnitTests;

public sealed class AccessScopeTests
{
    private static readonly Guid DocumentId = Guid.NewGuid();
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    private static DocumentRecord Document(string tenant = "tenant-a") =>
        new(DocumentId, tenant, "policy.pdf", "HR", "key", DocumentState.Ready, Now);

    private static AccessScope Scope(string tenant = "tenant-a", bool admin = false, params string[] groups) =>
        new(tenant, new HashSet<string> { "user-alice" }, groups.ToHashSet(), new HashSet<string> { "employee" }, admin);

    [Fact]
    public void UserGrantAllowsRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read) };
        Assert.True(Scope().CanRead(Document(), grants));
    }

    [Fact]
    public void GroupGrantAllowsRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Group, "hr", PermissionLevel.Read) };
        Assert.True(Scope(groups: "hr").CanRead(Document(), grants));
    }

    [Fact]
    public void RoleGrantAllowsRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Role, "employee", PermissionLevel.Read) };
        Assert.True(Scope().CanRead(Document(), grants));
    }

    [Fact]
    public void NoMatchingGrantDeniesRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Group, "finance", PermissionLevel.Read) };
        Assert.False(Scope(groups: "hr").CanRead(Document(), grants));
    }

    [Fact]
    public void CrossTenantGrantDoesNotAllowRead()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read) };
        Assert.False(Scope("tenant-b").CanRead(Document("tenant-a"), grants));
    }

    [Fact]
    public void AdministratorReadsWithinTenant()
    {
        Assert.True(Scope(admin: true).CanRead(Document(), []));
    }

    [Fact]
    public void AdministratorCannotCrossTenant()
    {
        Assert.False(Scope("tenant-b", admin: true).CanRead(Document("tenant-a"), []));
    }

    [Fact]
    public void GrantForAnotherDocumentDoesNotMatch()
    {
        var grants = new[] { new DocumentGrant(Guid.NewGuid(), PrincipalType.User, "user-alice", PermissionLevel.Read) };
        Assert.False(Scope().CanRead(Document(), grants));
    }

    [Fact]
    public void ExplanationAlwaysAgreesWithCanRead()
    {
        var cases = new (string Name, AccessScope Scope, DocumentGrant[] Grants, DocumentRecord Doc)[]
        {
            ("user", Scope(), [new(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read)], Document()),
            ("group", Scope(groups: "hr"), [new(DocumentId, PrincipalType.Group, "hr", PermissionLevel.Read)], Document()),
            ("role", Scope(), [new(DocumentId, PrincipalType.Role, "employee", PermissionLevel.Read)], Document()),
            ("no-grants", Scope(), [], Document()),
            ("other-document", Scope(), [new(Guid.NewGuid(), PrincipalType.User, "user-alice", PermissionLevel.Read)], Document()),
            ("cross-tenant", Scope("tenant-b"), [new(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read)], Document()),
            ("cross-tenant-admin", Scope("tenant-b", admin: true), [], Document()),
            ("admin", Scope(admin: true), [], Document())
        };

        foreach (var (name, scope, grants, doc) in cases)
            Assert.True(scope.CanRead(doc, grants) == scope.Explain(doc, grants).Allowed, name);
    }

    [Fact]
    public void ExplanationNamesTheGrantThatGrantedAccess()
    {
        var grants = new[] { new DocumentGrant(DocumentId, PrincipalType.Role, "employee", PermissionLevel.Read) };

        var decision = Scope().Explain(Document(), grants);

        Assert.True(decision.Allowed);
        Assert.Contains("role 'employee'", decision.Reason);
        Assert.True(Assert.Single(decision.Grants).Counts);
    }

    [Fact]
    public void ExplanationDistinguishesNoGrantsFromNoMatchingGrant()
    {
        var withoutGrants = Scope().Explain(Document(), []);
        var unmatched = Scope().Explain(Document(),
            [new DocumentGrant(DocumentId, PrincipalType.Group, "finance", PermissionLevel.Read)]);

        Assert.False(withoutGrants.Allowed);
        Assert.Contains("no grants", withoutGrants.Reason);
        Assert.False(unmatched.Allowed);
        Assert.Contains("No grant applies", unmatched.Reason);
        Assert.False(Assert.Single(unmatched.Grants).Counts);
    }

    [Fact]
    public void ExplanationReportsTheTenantBoundaryBeforeAnyGrant()
    {
        var decision = Scope("tenant-b", admin: true)
            .Explain(Document("tenant-a"),
                [new DocumentGrant(DocumentId, PrincipalType.User, "user-alice", PermissionLevel.Read)]);

        Assert.False(decision.Allowed);
        Assert.Contains("tenant 'tenant-a'", decision.Reason);
    }
}
