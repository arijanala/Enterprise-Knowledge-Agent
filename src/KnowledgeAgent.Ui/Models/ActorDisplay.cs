namespace KnowledgeAgent.Ui.Models;

/// <summary>
/// Human-readable actor labels for display only. The stable subject id is always shown as
/// secondary detail and remains the value used for authorization and audit correlation.
/// </summary>
public static class ActorDisplay
{
    public const string UnknownUser = "Unknown user";

    public static string Label(string? subjectId, string? displayName)
    {
        if (!string.IsNullOrWhiteSpace(displayName)) return displayName.Trim();
        if (string.IsNullOrWhiteSpace(subjectId)) return UnknownUser;

        var id = subjectId.Trim();
        if (string.Equals(id, "system", StringComparison.OrdinalIgnoreCase)) return "System";
        if (string.Equals(id, "policy", StringComparison.OrdinalIgnoreCase)) return "Policy";

        // Historical rows with only a subject id keep a short, recognisable id in the fallback.
        var shortened = id.Length <= 8 ? id : id[..8] + "…";
        return $"{UnknownUser} ({shortened})";
    }
}
