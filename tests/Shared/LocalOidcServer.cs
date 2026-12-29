using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;

namespace KnowledgeAgent.TestSupport;

/// <summary>
/// A real local OpenID Connect discovery and JWKS endpoint backed by a generated RSA key. The API's
/// normal JWT bearer configuration points at it, so negative token tests exercise the real
/// validation pipeline (issuer, audience, signature, lifetime and tenant claim) without Keycloak.
/// </summary>
public sealed class LocalOidcServer : IAsyncDisposable
{
    private readonly RSA _rsa = RSA.Create(2048);
    private readonly RsaSecurityKey _key;
    private WebApplication? _app;

    public LocalOidcServer()
    {
        _key = new RsaSecurityKey(_rsa) { KeyId = "test-key" };
    }

    public string Issuer { get; private set; } = "";
    public string MetadataUrl => Issuer + "/.well-known/openid-configuration";
    public SigningCredentials SigningCredentials => new(_key, SecurityAlgorithms.RsaSha256);

    public static async Task<LocalOidcServer> StartAsync()
    {
        var server = new LocalOidcServer();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        server._app = app;

        app.MapGet("/realms/test/.well-known/openid-configuration", (HttpContext context) =>
        {
            var issuer = server.Issuer;
            return Results.Json(new
            {
                issuer,
                jwks_uri = issuer + "/.well-known/jwks.json",
                token_endpoint = issuer + "/token",
                authorization_endpoint = issuer + "/auth",
                response_types_supported = new[] { "code" },
                subject_types_supported = new[] { "public" },
                id_token_signing_alg_values_supported = new[] { "RS256" }
            });
        });
        app.MapGet("/realms/test/.well-known/jwks.json", () =>
        {
            var parameters = server._rsa.ExportParameters(false);
            return Results.Json(new
            {
                keys = new[]
                {
                    new
                    {
                        kty = "RSA",
                        use = "sig",
                        kid = server._key.KeyId,
                        alg = "RS256",
                        n = Base64UrlEncoder.Encode(parameters.Modulus!),
                        e = Base64UrlEncoder.Encode(parameters.Exponent!)
                    }
                }
            });
        });

        await app.StartAsync();
        server.Issuer = app.Urls.First().TrimEnd('/') + "/realms/test";
        return server;
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
            _app = null;
        }
        _rsa.Dispose();
    }
}
