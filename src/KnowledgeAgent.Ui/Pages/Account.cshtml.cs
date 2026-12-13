using System.Globalization;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace KnowledgeAgent.Ui.Pages;

/// <summary>
/// Explains the session the API will see: tenant, groups, roles and subject. This is the first
/// place to look when a user cannot retrieve a document, because every ACL decision is derived
/// from these claims and never from anything the browser sends.
/// </summary>
[Authorize]
public sealed class AccountModel : PageModel
{
    public sealed record ClaimView(string Type, string Value);

    public string? TenantId { get; private set; }
    public string? Subject { get; private set; }
    public string? UserName { get; private set; }
    public string? DisplayName { get; private set; }
    public string? Email { get; private set; }
    public IReadOnlyList<string> Groups { get; private set; } = [];
    public IReadOnlyList<string> Roles { get; private set; } = [];
    public IReadOnlyList<ClaimView> OtherClaims { get; private set; } = [];
    public DateTimeOffset? TokenExpiresAt { get; private set; }
    public bool CanRefresh { get; private set; }

    public bool IsAdministrator => User.IsInRole("administrator");

    public async Task OnGetAsync()
    {
        TenantId = User.FindFirst("tenant_id")?.Value;
        Subject = User.FindFirst("sub")?.Value;
        UserName = User.FindFirst("preferred_username")?.Value ?? User.Identity?.Name;
        DisplayName = User.FindFirst("name")?.Value;
        Email = User.FindFirst("email")?.Value;
        Groups = Values("groups");
        Roles = RolesWithRealmAccess();

        var shown = new HashSet<string>(StringComparer.Ordinal)
        {
            "tenant_id", "sub", "preferred_username", "name", "email", "groups", "roles", "realm_access"
        };
        OtherClaims = User.Claims
            .Where(claim => !shown.Contains(claim.Type))
            .Select(claim => new ClaimView(claim.Type, claim.Value))
            .ToArray();

        var auth = await HttpContext.AuthenticateAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        if (!auth.Succeeded || auth.Properties is null) return;

        var expiresAt = auth.Properties.GetTokenValue("expires_at");
        if (DateTimeOffset.TryParse(expiresAt, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
            TokenExpiresAt = parsed;
        CanRefresh = !string.IsNullOrWhiteSpace(auth.Properties.GetTokenValue("refresh_token"));
    }

    /// <summary>
    /// The API reads both the <c>roles</c> claim and the <c>realm_access.roles</c> array, so the
    /// page shows the same union instead of only what one mapper emitted.
    /// </summary>
    private IReadOnlyList<string> RolesWithRealmAccess()
    {
        var roles = new HashSet<string>(Values("roles"), StringComparer.Ordinal);
        var raw = User.FindFirst("realm_access")?.Value;
        if (string.IsNullOrWhiteSpace(raw)) return roles.Order(StringComparer.Ordinal).ToArray();

        try
        {
            using var document = JsonDocument.Parse(raw);
            if (document.RootElement.TryGetProperty("roles", out var array) && array.ValueKind == JsonValueKind.Array)
            {
                foreach (var role in array.EnumerateArray())
                {
                    if (role.ValueKind == JsonValueKind.String && role.GetString() is { Length: > 0 } value)
                        roles.Add(value);
                }
            }
        }
        catch (JsonException)
        {
            // A malformed realm_access claim contributes no roles, same as the API.
        }

        return roles.Order(StringComparer.Ordinal).ToArray();
    }

    private IReadOnlyList<string> Values(string claimType) =>
        User.FindAll(claimType)
            .Select(claim => claim.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.Ordinal)
            .ToArray();
}
