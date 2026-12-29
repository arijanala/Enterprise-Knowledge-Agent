using System.Security.Claims;
using System.Text.Json;

namespace KnowledgeAgent.Ui.Services;

/// <summary>
/// Reads the token's team names (the <c>groups</c> claim). Keycloak emits repeated claims or a JSON
/// array depending on the mapper, so both shapes are accepted, the same way the API reads them.
/// </summary>
public static class ClaimGroups
{
    public static IReadOnlyList<string> Read(ClaimsPrincipal principal)
    {
        var groups = new HashSet<string>(StringComparer.Ordinal);
        foreach (var claim in principal.FindAll("groups"))
        {
            var value = claim.Value;
            if (string.IsNullOrWhiteSpace(value)) continue;
            if (value.TrimStart().StartsWith('['))
            {
                string[]? parsed = null;
                try { parsed = JsonSerializer.Deserialize<string[]>(value); }
                catch (JsonException) { }
                if (parsed is not null)
                {
                    foreach (var item in parsed)
                        if (!string.IsNullOrWhiteSpace(item)) groups.Add(item);
                    continue;
                }
            }
            groups.Add(value);
        }
        return groups.Order(StringComparer.Ordinal).ToArray();
    }
}
