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
        var shortened = ShortId(id);
        return $"{UnknownUser} ({shortened})";
    }

    /// <summary>
    /// Compact secondary form of a stable subject id for table cells. The full id stays available
    /// in the element's tooltip and remains the authoritative identifier.
    /// </summary>
    public static string ShortId(string? subjectId)
    {
        if (string.IsNullOrWhiteSpace(subjectId)) return string.Empty;
        var id = subjectId.Trim();
        return id.Length <= 8 ? id : id[..8] + "…";
    }
}
