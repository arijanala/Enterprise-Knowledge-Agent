using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using KnowledgeAgent.TestSupport;

namespace KnowledgeAgent.SecurityTests;

/// <summary>
/// Negative JWT tests against the API's real JWT bearer configuration: the factory keeps the
/// production authentication setup and points discovery at a local OIDC/JWKS server.
/// </summary>
public sealed class JwtAuthenticationTests
{
    private const string Audience = "knowledge-api";

    [Fact]
    public async Task ValidTokenWithTenantClaimAndEmployeeRoleReadsRuns()
    {
        await using var oidc = await LocalOidcServer.StartAsync();
        using var factory = Factory(oidc);
        using var client = factory.CreateClient();
        var token = Token(oidc, oidc.Issuer, Audience,
            new Claim("sub", "alice"),
            new Claim("preferred_username", "alice"),
            new Claim("tenant_id", "tenant-a"),
            new Claim("roles", "employee"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var response = await client.GetAsync("/api/agent/runs");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithoutTenantClaimIsRejected()
    {
        await using var oidc = await LocalOidcServer.StartAsync();
        using var factory = Factory(oidc);
        using var client = factory.CreateClient();
        var token = Token(oidc, oidc.Issuer, Audience,
            new Claim("sub", "alice"),
            new Claim("preferred_username", "alice"),
            new Claim("roles", "employee"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var response = await client.GetAsync("/api/agent/runs");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithWrongIssuerIsRejected()
    {
        await using var oidc = await LocalOidcServer.StartAsync();
        using var factory = Factory(oidc);
        using var client = factory.CreateClient();
        var token = Token(oidc, "http://localhost:9999/realms/other", Audience,
            new Claim("sub", "alice"),
            new Claim("preferred_username", "alice"),
            new Claim("tenant_id", "tenant-a"),
            new Claim("roles", "employee"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var response = await client.GetAsync("/api/agent/runs");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task TokenWithWrongAudienceIsRejected()
    {
        await using var oidc = await LocalOidcServer.StartAsync();
        using var factory = Factory(oidc);
        using var client = factory.CreateClient();
        var token = Token(oidc, oidc.Issuer, "other-api",
            new Claim("sub", "alice"),
            new Claim("preferred_username", "alice"),
            new Claim("tenant_id", "tenant-a"),
            new Claim("roles", "employee"));
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var response = await client.GetAsync("/api/agent/runs");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static string Token(
        LocalOidcServer oidc, string issuer, string audience, params Claim[] claims)
    {
        var token = new JwtSecurityToken(
            issuer: issuer,
            audience: audience,
            claims: claims,
            notBefore: DateTime.UtcNow.AddMinutes(-1),
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: oidc.SigningCredentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static TestWebApplicationFactory Factory(LocalOidcServer oidc) =>
        new(testAuthentication: false,
            settings: new Dictionary<string, string?>
            {
                ["Authentication:Authority"] = oidc.Issuer,
                ["Authentication:ValidIssuer"] = oidc.Issuer,
                ["Authentication:MetadataAddress"] = oidc.MetadataUrl,
                ["Authentication:Audience"] = Audience,
                ["Authentication:RequireHttpsMetadata"] = "false"
            });
}
